using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Linear;

/// <summary>Why Linear refused a call.</summary>
public enum LinearRefusal { Unauthenticated, Forbidden, RateLimited, Other }

/// <summary>
/// Linear refused a call. <see cref="Exception.Message"/> is what a failed check records (C31.5): the status or
/// Linear's machine-readable error code, never its own text.
/// </summary>
public sealed class LinearApiException(LinearRefusal refusal, string message, TimeSpan? retryAfter = null) : SourceReadException(message)
{
    public LinearRefusal Refusal { get; } = refusal;

    public TimeSpan? Wait { get; } = retryAfter;
}

/// <summary>
/// Linear's GraphQL API (CONTRACTS C39.2) through <see cref="OutboundHttp"/>: <c>POST {Api}/graphql</c> with a query
/// whose text is fixed here, its operation name, and variables Arxtic builds. An API key goes as
/// <c>Authorization: &lt;key&gt;</c>, an OAuth token as <c>Bearer</c>. A 401 or <c>AUTHENTICATION_ERROR</c>, a
/// <c>FORBIDDEN</c>, and a 429 or <c>RATELIMITED</c> (with <c>Retry-After</c>, else <c>X-RateLimit-Requests-Reset</c>)
/// each throw a <see cref="LinearApiException"/> that says which.
/// </summary>
public sealed partial class LinearApi(OutboundHttp http, IOptions<LinearOptions> options, TimeProvider time)
{
    /// <summary>The most one answer may hold.</summary>
    public const int MaxResponseBytes = SourceRequests.MaxBytes;

    public const string ViewerOperation = "ArxticViewer";
    public const string IssuesOperation = "ArxticIssues";

    public const string ViewerQuery = "query ArxticViewer { viewer { id organization { id name } } }";

    public const string IssuesQuery =
        "query ArxticIssues($filter: IssueFilter, $first: Int) { issues(filter: $filter, first: $first, orderBy: updatedAt) " +
        "{ nodes { identifier title url state { name } assignee { name } priority createdAt updatedAt description } } }";

    private static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = 64 };

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,59}$", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorCode();

    public LinearOptions Options { get; } = options.Value;

    /// <summary>The <c>Authorization</c> header for a credential: the bare API key, or <c>Bearer</c> for an OAuth token.</summary>
    public static string Authorization(CredentialKind kind, string token) =>
        kind == CredentialKind.OAuth ? new AuthenticationHeaderValue("Bearer", token).ToString() : token;

    /// <summary>The account behind <paramref name="authorization"/>: Linear's organization.</summary>
    public async Task<OutsideProfile> ViewerAsync(string authorization, CancellationToken ct)
    {
        var data = await QueryAsync(authorization, ViewerOperation, ViewerQuery, variables: null, ct);
        if (!data.TryGetProperty("viewer", out var viewer) || viewer.ValueKind != JsonValueKind.Object
            || !viewer.TryGetProperty("organization", out var organization) || organization.ValueKind != JsonValueKind.Object
            || String(organization, "id") is not { Length: > 0 and <= 200 } id)
            throw new SourceReadException("Linear's answer has no organization for this account.");
        var name = Jira.IssueText.OneLine(String(organization, "name")) is { Length: > 0 } given ? Clip(given) : "Linear";
        return new OutsideProfile(id, $"Linear ({name})", JsonSerializer.Serialize(new { organization = name }));
    }

    /// <summary>
    /// Runs <paramref name="query"/> and answers its <c>data</c>. Any error in the answer fails the call: a partial
    /// answer is never read.
    /// </summary>
    public async Task<JsonElement> QueryAsync(string authorization, string operation, string query, JsonObject? variables, CancellationToken ct)
    {
        var body = new JsonObject { ["query"] = query, ["operationName"] = operation };
        if (variables is not null)
            body["variables"] = variables;

        var response = await http.SendAsync(new OutboundRequest(Options.GraphQl, HttpMethod.Post)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            Headers = [new("Authorization", authorization), new("Accept", "application/json")],
            Timeout = SourceRequests.ProviderTimeout,
            MaxBytes = MaxResponseBytes
        }, ct);

        if (response.Status == HttpStatusCode.Unauthorized)
            throw new LinearApiException(LinearRefusal.Unauthenticated, "Linear didn't accept the credential.");
        if (response.Status == HttpStatusCode.TooManyRequests)
            throw RateLimited(response);

        JsonElement answer = default;
        var parsed = false;
        try
        {
            using var document = JsonDocument.Parse(response.Body, ReadOptions);
            answer = document.RootElement.Clone();
            parsed = answer.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            // Judged below.
        }

        if (parsed && answer.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            var codes = errors.EnumerateArray().Select(Code).ToList();
            if (codes.Contains("RATELIMITED"))
                throw RateLimited(response);
            if (codes.Contains("AUTHENTICATION_ERROR"))
                throw new LinearApiException(LinearRefusal.Unauthenticated, "Linear didn't accept the credential.");
            if (codes.Contains("FORBIDDEN"))
                throw new LinearApiException(LinearRefusal.Forbidden, "Linear answered FORBIDDEN: this account can't read those issues.");
            var code = codes.FirstOrDefault(c => c is not null);
            throw new LinearApiException(LinearRefusal.Other, code is null
                ? $"Linear refused the query ({(int)response.Status})."
                : $"Linear refused the query ({code}).");
        }
        if (!response.IsSuccess)
            throw new LinearApiException(LinearRefusal.Other, $"Linear answered {(int)response.Status}.");
        if (!parsed || !answer.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new LinearApiException(LinearRefusal.Other, "Linear answered with something other than GraphQL data.");
        return data;
    }

    /// <summary>A rate-limit refusal, waiting for <c>Retry-After</c>, else until <c>X-RateLimit-Requests-Reset</c> (epoch milliseconds).</summary>
    private LinearApiException RateLimited(OutboundResponse response)
    {
        var wait = response.RetryAfter;
        if (wait is null && response.Header("X-RateLimit-Requests-Reset") is { } reset
            && long.TryParse(reset, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) && ms is > 0 and <= 253_402_300_799_999)
        {
            var delay = DateTimeOffset.FromUnixTimeMilliseconds(ms) - time.GetUtcNow();
            wait = delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
        }
        return new LinearApiException(LinearRefusal.RateLimited, "Linear is rate-limiting requests.", wait);
    }

    /// <summary>An error's <c>extensions.code</c>, when it's a code (upper case and underscores); never Linear's message.</summary>
    private static string? Code(JsonElement error) =>
        error.ValueKind == JsonValueKind.Object && error.TryGetProperty("extensions", out var extensions) && extensions.ValueKind == JsonValueKind.Object
        && String(extensions, "code") is { } code && ErrorCode().IsMatch(code)
            ? code
            : null;

    private static string Clip(string name) => name.Length <= 100 ? name : name[..100].TrimEnd();

    internal static string? String(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
