using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Jira;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Connectors.Linear;

/// <summary>
/// Linear issues by a structured filter (CONTRACTS C39.2), through the project's Linear credential: a pasted API key
/// or, when <c>Sources:Linear</c> has an OAuth client, an OAuth token.
/// <list type="bullet">
/// <item>One fixed GraphQL query: <c>issues(filter: $filter, first: $first, orderBy: updatedAt)</c>, with the filter
/// built from the settings (<see cref="LinearSettings.Filter"/>). Raw GraphQL is never sent.</item>
/// <item>The validator is <c>linear:&lt;SHA-256 of each identifier:updatedAt&gt;</c>: the same list is NotModified.</item>
/// <item>The text is a Markdown table (ID, Title, State, Assignee, Updated); each issue is an item keyed
/// <c>linear:&lt;identifier&gt;</c> with its state, assignee, priority and the description's first 2,000 characters.</item>
/// <item>A refused credential is renewed once when someone signed in, else the account has to be connected again; a 429 or
/// <c>RATELIMITED</c> postpones the check. Errors never hold Linear's own text.</item>
/// </list>
/// </summary>
public sealed class LinearConnector(
    LinearApi api,
    ICredentialAccess credentials,
    ILogger<LinearConnector> logger) : ISourceConnector
{
    private const string ProviderName = "Linear";

    /// <summary>Linear's priorities, 0 to 4.</summary>
    private static readonly string[] Priorities = ["No priority", "Urgent", "High", "Medium", "Low"];

    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        var (settings, invalid) = LinearSettings.Parse(source.ConnectionConfig);
        if (settings is null)
            throw new SourceReadException(invalid!);

        var credential = await credentials.GetAsync(source.ProjectId, ConnectorType.Linear, cancellationToken);
        var data = await IssuesAsync(settings, credential, cancellationToken);
        var issues = ReadIssues(data, settings);

        var validator = IssueText.Validator("linear", issues.Select(i => $"{i.Identifier}:{i.UpdatedRaw}"));
        if (previous?.ETag == validator)
            return ConnectorFetch.Unmodified(validator);

        logger.LogDebug("Linear source {SourceId}: {Count} issues", source.Id, issues.Count);
        var text = issues.Count == 0
            ? "No Linear issues match these settings."
            : IssueText.Table(["ID", "Title", "State", "Assignee", "Updated"],
                issues.Select(i => (IReadOnlyList<string?>)[i.Identifier, i.Title, i.State, i.Assignee, IssueText.When(i.Updated) is { Length: > 0 } when ? when : i.UpdatedRaw]));
        return ConnectorFetch.Content(text, "text/markdown", etag: validator, items: issues.Select(i => i.Item).ToList());
    }

    public string? ValidateConfig(string? connectionConfig) => LinearSettings.Parse(connectionConfig).Error;

    /// <summary>Linear's address is the server's; the settings name no destination.</summary>
    public string? Destination(string? connectionConfig) => null;

    public ConnectorDescriptor Describe() => new(
        ConnectorType.Linear, ProviderName, ConnectorGroup.Issues, CredentialProvider: "linear", CredentialNeed.Required,
        api.Options.Configured ? [CredentialKind.Token, CredentialKind.OAuth] : [CredentialKind.Token],
        [
            new ConfigField("team", "Team", ConfigFieldKind.Text, Required: false,
                Help: "The team's key, as in its issue IDs. Every team when empty.", Placeholder: "ENG", MaxLength: LinearSettings.MaxChars),
            new ConfigField("states", "States", ConfigFieldKind.StringList, Required: false,
                Help: "Workflow states to read, such as In Progress and Todo. Every state when empty.",
                MaxLength: LinearSettings.MaxChars, Max: LinearSettings.MaxEntries),
            new ConfigField("labels", "Labels", ConfigFieldKind.StringList, Required: false,
                Help: "Issues with any of these labels.", MaxLength: LinearSettings.MaxChars, Max: LinearSettings.MaxEntries),
            new ConfigField("project", "Project", ConfigFieldKind.Text, Required: false,
                Help: "A project's name.", MaxLength: LinearSettings.MaxChars),
            new ConfigField("assignee", "Assignee", ConfigFieldKind.Select, Required: false,
                Help: "The owner is the person whose API key or sign-in connected Linear.", Placeholder: "Anyone", Options: ["me"]),
            new ConfigField("maxItems", "Most issues", ConfigFieldKind.Number, Required: false,
                Help: $"The most recently updated first; {LinearSettings.DefaultMaxItems} when empty.", Min: 1, Max: LinearSettings.MaxItemsLimit)
        ],
        HookModes: [HookMode.Linear], AppHook: false, ListsItems: true, CheckInterval.Hourly, Available: true);

    private async Task<JsonElement> IssuesAsync(LinearSettings settings, ConnectorCredential credential, CancellationToken ct)
    {
        var variables = new JsonObject { ["filter"] = settings.Filter(), ["first"] = settings.MaxItems };
        while (true)
        {
            try
            {
                return await api.QueryAsync(LinearApi.Authorization(credential.Kind, credential.AccessToken),
                    LinearApi.IssuesOperation, LinearApi.IssuesQuery, (JsonObject)variables.DeepClone(), ct);
            }
            catch (LinearApiException refused) when (refused.Refusal == LinearRefusal.Unauthenticated)
            {
                credential = await credentials.RenewAsync(credential, ct);
            }
            catch (LinearApiException refused) when (refused.Refusal == LinearRefusal.RateLimited)
            {
                throw SourceBusyException.RateLimited(ProviderName, refused.Wait);
            }
        }
    }

    private sealed record Issue(string Identifier, string? Title, string? State, string Assignee, string? UpdatedRaw, DateTimeOffset? Updated,
        SourceItem Item);

    private static List<Issue> ReadIssues(JsonElement data, LinearSettings settings)
    {
        if (!data.TryGetProperty("issues", out var connection) || connection.ValueKind != JsonValueKind.Object
            || !connection.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            throw new SourceReadException("Linear's answer has no issues list.");

        var issues = new List<Issue>();
        foreach (var node in nodes.EnumerateArray().Take(settings.MaxItems))
        {
            if (node.ValueKind != JsonValueKind.Object || LinearApi.String(node, "identifier") is not { Length: > 0 and <= 100 } identifier)
                throw new SourceReadException("Linear's answer holds an issue without an identifier.");
            var title = LinearApi.String(node, "title");
            var state = Name(node, "state");
            var assignee = Name(node, "assignee") ?? "Unassigned";
            var priority = node.TryGetProperty("priority", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var level)
                           && level is >= 0 and < 5
                ? Priorities[(int)level]
                : null;
            var updatedRaw = LinearApi.String(node, "updatedAt");
            var created = IssueText.ParseTime(LinearApi.String(node, "createdAt"));

            var item = new SourceItem($"linear:{identifier}", $"{identifier} {title}".Trim(), IssueText.WebUrl(LinearApi.String(node, "url")), created,
                IssueText.Item([("State", state), ("Assignee", assignee), ("Priority", priority)], LinearApi.String(node, "description")));
            issues.Add(new Issue(identifier, title, state, assignee, updatedRaw, IssueText.ParseTime(updatedRaw), item));
        }
        return issues;
    }

    private static string? Name(JsonElement node, string key) =>
        node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Object ? LinearApi.String(value, "name") : null;
}
