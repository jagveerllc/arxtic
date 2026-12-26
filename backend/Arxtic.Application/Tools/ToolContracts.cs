using System.Text.Json;

namespace Arxtic.Application.Tools;

/// <summary>
/// What an API key (or the assistant) may do (CONTRACTS C26, C27.2). A tool needs its one scope; the caller's role
/// still decides what it may do with it, so a Viewer's key only ever reads (C26.1).
/// </summary>
[Flags]
public enum ToolScope
{
    None = 0,
    Read = 1,
    Comment = 2,
    Suggest = 4,
    Apply = 8,
    Manage = 16
}

/// <summary>Who calls a tool: the MCP server (C27) or the assistant (C28).</summary>
public enum ToolClient
{
    Mcp,
    Assistant
}

/// <summary>
/// The person a tool acts for, in one workspace, with the scopes their key (or the assistant) has. Tools send the
/// same commands and queries as the API with <see cref="Sub"/> and <see cref="WorkspaceSlug"/>, so the person's role
/// and access today decide the rest (C26.1). <see cref="AuthorName"/> is what suggestions are attributed to:
/// "Claude (Alice's agent)" or "Arxtic for Alice". <see cref="ApiKeyId"/> is set for an API key, for the log.
/// <see cref="AgentName"/> is the agent's own name ("Claude": the key's, or the connected app's), which
/// comments show as "via Claude"; null for the assistant.
/// </summary>
public sealed record ToolCaller(
    string Sub,
    Guid UserId,
    string UserName,
    Guid WorkspaceId,
    string WorkspaceSlug,
    ToolScope Scopes,
    ToolClient Client,
    string AuthorName,
    Guid? ApiKeyId,
    string? AgentName = null,
    bool IsConnector = false);

/// <summary>
/// One tool (CONTRACTS C26.2), the same for MCP and the assistant. <see cref="InputSchema"/> and
/// <see cref="OutputSchema"/> are JSON Schema 2020-12, built once; a snapshot test pins them.
/// </summary>
public interface IArxticTool
{
    /// <summary>snake_case, as in C26.2.</summary>
    string Name { get; }

    string Description { get; }

    /// <summary>The scope a caller needs (<see cref="ToolScope.None"/> never: every tool needs one).</summary>
    ToolScope Scope { get; }

    bool Allows(ToolScope scopes) => scopes.HasFlag(Scope);

    JsonElement InputSchema { get; }

    JsonElement OutputSchema { get; }

    /// <summary>
    /// The clients that see this tool (C26.2): every tool for MCP but <c>read_source</c>, which only the assistant
    /// gets; the Read tools for the assistant.
    /// </summary>
    IReadOnlyList<ToolClient> Clients => Scope == ToolScope.Read ? [ToolClient.Mcp, ToolClient.Assistant] : [ToolClient.Mcp];

    /// <exception cref="ToolException">Every refusal, with a code from <see cref="ToolErrors"/>.</exception>
    Task<ToolResult> InvokeAsync(ToolCaller caller, JsonElement input, CancellationToken cancellationToken);
}

/// <summary>
/// A tool's answer: <see cref="Structured"/> follows the tool's output schema, <see cref="Text"/> is the same for a
/// client that reads text. Together they are at most <c>Tools:MaxResultBytes</c> (C26.2). <see cref="Truncated"/> says
/// something was left out; <see cref="NextCursor"/> continues a list or a document.
/// </summary>
public sealed record ToolResult(JsonElement Structured, string Text, bool Truncated = false, string? NextCursor = null);

/// <summary>A refusal, with a code from <see cref="ToolErrors"/> (C26.1).</summary>
public sealed class ToolException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>The tools, by client and by name.</summary>
public interface IToolRegistry
{
    IReadOnlyList<IArxticTool> For(ToolClient client);

    IArxticTool? Find(string name);
}

/// <summary>The codes a <see cref="ToolException"/> carries (CONTRACTS C26.1), taken from the API's problem types.</summary>
public static class ToolErrors
{
    public const string NotFound = "not-found";
    public const string Forbidden = "forbidden";
    public const string InsufficientScope = "insufficient-scope";
    public const string InvalidInput = "invalid-input";
    public const string Conflict = "conflict";
    public const string SuggestionResolved = "suggestion-resolved";

    /// <summary>A suggestion the guardrails flagged, by an agent or the assistant: only a person accepts it (C26.1).</summary>
    public const string NeedsPerson = "needs-person";
    public const string LimitReached = "limit-reached";
    public const string FeatureNotIncluded = "feature-not-included";
    public const string RateLimited = "rate-limited";
    public const string CollabUnavailable = "collab-unavailable";
    public const string AiUnavailable = "ai-unavailable";

    /// <summary>Anything else that went wrong on the server: the message says nothing more.</summary>
    public const string Internal = "internal";

    public static readonly IReadOnlyList<string> All =
    [
        NotFound, Forbidden, InsufficientScope, InvalidInput, Conflict, SuggestionResolved, NeedsPerson, LimitReached,
        FeatureNotIncluded, RateLimited, CollabUnavailable, AiUnavailable, Internal
    ];
}
