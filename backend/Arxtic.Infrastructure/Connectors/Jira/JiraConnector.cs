using System.Globalization;
using System.Net;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Atlassian;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Connectors.Jira;

/// <summary>
/// Jira issues by JQL (CONTRACTS C39.1), through the project's Jira credential: a pasted Cloud API token (Basic
/// <c>email:token</c>) or Data Center personal access token (Bearer), whose metadata names the site
/// (<see cref="AtlassianApi"/>).
/// <list type="bullet">
/// <item>Cloud searches with <c>POST &lt;site&gt;/rest/api/3/search/jql</c> (the enhanced search); Data Center with
/// <c>POST &lt;site&gt;/rest/api/2/search</c>. One page of <c>maxItems</c> issues.</item>
/// <item>The validator is <c>jira:&lt;SHA-256 of each key:updated, and the extra fields asked for&gt;</c>: the same
/// list is NotModified.</item>
/// <item>The text is a Markdown table (Key, Summary, Status, Assignee, Updated, then any extra field); each issue is an
/// item keyed <c>jira:&lt;KEY&gt;</c> with its status, assignee, priority, extra fields and the description's first
/// 2,000 characters (Atlassian Document Format read as text).</item>
/// </list>
/// </summary>
public sealed class JiraConnector(AtlassianApi api, ILogger<JiraConnector> logger) : ISourceConnector
{
    private const string ProviderName = "Jira";

    /// <summary>The most one search answer may hold.</summary>
    public const int MaxResponseBytes = SourceRequests.MaxBytes;

    /// <summary>The most an extra field's value shows.</summary>
    private const int MaxFieldChars = 200;

    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        var (settings, invalid) = JiraSettings.Parse(source.ConnectionConfig);
        if (settings is null)
            throw new SourceReadException(invalid!);

        var session = await api.SessionAsync(AtlassianProduct.Jira, source.ProjectId, cancellationToken);
        var answer = await SearchAsync(session, settings, cancellationToken);
        var issues = ReadIssues(answer, session.Site, settings);

        var validator = IssueText.Validator("jira",
            issues.Select(i => $"{i.Key}:{i.UpdatedRaw}").Prepend("fields:" + string.Join(',', settings.ExtraFields)));
        if (previous?.ETag == validator)
            return ConnectorFetch.Unmodified(validator);

        logger.LogDebug("Jira source {SourceId}: {Count} issues", source.Id, issues.Count);
        return ConnectorFetch.Content(Text(issues, settings), "text/markdown", etag: validator, items: issues.Select(i => i.Item).ToList());
    }

    public string? ValidateConfig(string? connectionConfig) => JiraSettings.Parse(connectionConfig).Error;

    /// <summary>The site comes from the credential; the settings name no destination.</summary>
    public string? Destination(string? connectionConfig) => null;

    public ConnectorDescriptor Describe() => new(
        ConnectorType.Jira, ProviderName, ConnectorGroup.Issues, CredentialProvider: "jira", CredentialNeed.Required, [CredentialKind.Token],
        [
            new ConfigField("jql", "JQL query", ConfigFieldKind.Textarea, Required: true,
                Help: "Which issues to read, in Jira's query language, as in Jira's issue search. Its ORDER BY sets the order.",
                Placeholder: "project = ENG AND status != Done ORDER BY updated DESC", MaxLength: JiraSettings.MaxJqlChars),
            new ConfigField("maxItems", "Most issues", ConfigFieldKind.Number, Required: false,
                Help: $"{JiraSettings.DefaultMaxItems} when empty.", Min: 1, Max: JiraSettings.MaxItemsLimit),
            new ConfigField("fields", "More fields", ConfigFieldKind.StringList, Required: false,
                Help: "Jira field IDs to show with each issue, such as labels or customfield_10016. Summary, status, assignee, priority and the description are always read.",
                MaxLength: 64, Max: JiraSettings.MaxFields)
        ],
        HookModes: [HookMode.Jira], AppHook: false, ListsItems: true, CheckInterval.Hourly, Available: true);

    private Task<JsonElement> SearchAsync(AtlassianSession session, JiraSettings settings, CancellationToken ct)
    {
        var cloud = session.Site.Flavor == AtlassianFlavor.Cloud;
        var body = new Dictionary<string, object>
        {
            ["jql"] = settings.Jql,
            ["maxResults"] = settings.MaxItems,
            ["fields"] = settings.RequestedFields
        };
        if (!cloud)
            body["startAt"] = 0;
        return api.SendAsync(session, cloud ? "/search/jql" : "/search", body, MaxResponseBytes, Refusal, ct);
    }

    private static string? Refusal(HttpStatusCode status) => status switch
    {
        HttpStatusCode.BadRequest => "the JQL query isn't valid on this site, or names a field it doesn't have.",
        HttpStatusCode.Forbidden => "this account can't search the site.",
        HttpStatusCode.NotFound => "the site has no issue search at this address. Check the site's address and kind (Cloud or Data Center).",
        _ => null
    };

    private sealed record Issue(string Key, string? Summary, string? Status, string? Assignee, string? Priority, string? UpdatedRaw,
        DateTimeOffset? Updated, IReadOnlyList<string?> Extras, SourceItem Item);

    private static List<Issue> ReadIssues(JsonElement answer, AtlassianSite site, JiraSettings settings)
    {
        if (!answer.TryGetProperty("issues", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new SourceReadException("Jira's answer has no issues list. Check the site's kind (Cloud or Data Center).");

        var issues = new List<Issue>();
        foreach (var issue in list.EnumerateArray().Take(settings.MaxItems))
        {
            if (issue.ValueKind != JsonValueKind.Object || String(issue, "key") is not { Length: > 0 and <= 255 } key)
                throw new SourceReadException("Jira's answer holds an issue without a key.");
            var fields = issue.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;

            var summary = String(fields, "summary");
            var status = Name(fields, "status");
            var assignee = Name(fields, "assignee") ?? "Unassigned";
            var priority = Name(fields, "priority");
            var updatedRaw = String(fields, "updated");
            var updated = IssueText.ParseTime(updatedRaw);
            var created = IssueText.ParseTime(String(fields, "created"));
            var description = Description(fields);
            var extras = settings.ExtraFields.Select(name => FieldText(fields, name)).ToList();

            var facts = new List<(string, string?)> { ("Status", status), ("Assignee", assignee), ("Priority", priority ?? "None") };
            facts.AddRange(settings.ExtraFields.Select((name, i) => (name, extras[i])));
            var item = new SourceItem($"jira:{key}", $"{key} {summary}".Trim(), IssueText.WebUrl($"{site.Url}/browse/{Uri.EscapeDataString(key)}"), created,
                IssueText.Item(facts, description));
            issues.Add(new Issue(key, summary, status, assignee, priority, updatedRaw, updated, extras, item));
        }
        return issues;
    }

    private static string Text(IReadOnlyList<Issue> issues, JiraSettings settings)
    {
        if (issues.Count == 0)
            return "No Jira issues match this query.";
        IReadOnlyList<string> headers = ["Key", "Summary", "Status", "Assignee", "Updated", .. settings.ExtraFields];
        return IssueText.Table(headers, issues.Select(i =>
            (IReadOnlyList<string?>)[i.Key, i.Summary, i.Status, i.Assignee, IssueText.When(i.Updated) is { Length: > 0 } when ? when : i.UpdatedRaw, .. i.Extras]));
    }

    /// <summary>Cloud's description is Atlassian Document Format; Data Center's (API 2) is wiki markup, read as it is.</summary>
    private static string? Description(JsonElement fields)
    {
        if (fields.ValueKind != JsonValueKind.Object || !fields.TryGetProperty("description", out var description))
            return null;
        return description.ValueKind switch
        {
            JsonValueKind.Object => AtlassianDocument.ToText(description, IssueText.MaxDescriptionChars),
            JsonValueKind.String => description.GetString(),
            _ => null
        };
    }

    /// <summary>
    /// An extra field as text: a string, number or boolean as it is; an option, user, version or component by its
    /// <c>name</c>, <c>value</c>, <c>displayName</c> or <c>key</c>; a list of those joined by commas; rich text read as
    /// text. Null when the issue has no value.
    /// </summary>
    private static string? FieldText(JsonElement fields, string name)
    {
        if (fields.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in fields.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return Clip(Value(property.Value));
        return null;

        static string? Value(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Take(50).Select(Value).Where(v => !string.IsNullOrEmpty(v))) is { Length: > 0 } joined
                ? joined
                : null,
            JsonValueKind.Object when String(value, "type") == "doc" => AtlassianDocument.ToText(value, MaxFieldChars),
            JsonValueKind.Object => String(value, "name") ?? String(value, "value") ?? String(value, "displayName") ?? String(value, "key"),
            _ => null
        };

        static string? Clip(string? text) =>
            text is null ? null : text.Length <= MaxFieldChars ? text : text[..MaxFieldChars].TrimEnd() + "…";
    }

    /// <summary>An object field's <c>name</c> (status, priority) or <c>displayName</c> (a user).</summary>
    private static string? Name(JsonElement fields, string key) =>
        fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Object
            ? String(value, "displayName") ?? String(value, "name")
            : null;

    private static string? String(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
