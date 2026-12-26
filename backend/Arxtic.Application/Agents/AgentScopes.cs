using System.Security.Claims;
using Arxtic.Application.Tools;
using Arxtic.Domain.Workspaces;

namespace Arxtic.Application.Agents;

/// <summary>
/// API key scopes as tool scopes (C26, C27.2), and what a role allows: Viewers read only; Members and above may hold
/// every scope (<c>apply</c> and <c>manage</c> need Edit). A key's effective scopes are what it holds and its person's
/// role allows today, so a demoted Member's key only reads.
/// </summary>
public static class AgentScopes
{
    public const string Read = "read";
    public const string Comment = "comment";
    public const string Suggest = "suggest";
    public const string Apply = "apply";
    public const string Manage = "manage";

    /// <summary>Every key has the first.</summary>
    public static readonly string[] All = [Read, Comment, Suggest, Apply, Manage];

    /// <summary>The scopes the OAuth metadata names (C27.3): <c>arxtic.</c> and the scope.</summary>
    public const string OAuthPrefix = "arxtic.";

    private static readonly IReadOnlyDictionary<string, ToolScope> ByName = new Dictionary<string, ToolScope>(StringComparer.Ordinal)
    {
        [Read] = ToolScope.Read,
        [Comment] = ToolScope.Comment,
        [Suggest] = ToolScope.Suggest,
        [Apply] = ToolScope.Apply,
        [Manage] = ToolScope.Manage
    };

    public const ToolScope Every = ToolScope.Read | ToolScope.Comment | ToolScope.Suggest | ToolScope.Apply | ToolScope.Manage;

    /// <summary>The scopes named (each one known; unknown ones are left out).</summary>
    public static ToolScope Parse(IEnumerable<string> names) =>
        names.Aggregate(ToolScope.None, (all, name) => ByName.TryGetValue(name, out var scope) ? all | scope : all);

    /// <summary>The scopes a caller holds: a key's (<c>read</c>) or a connection's (<c>arxtic.read</c>).</summary>
    public static ToolScope Of(ClaimsPrincipal caller) =>
        Parse(caller.FindAll("scope").Select(c => c.Value.StartsWith(OAuthPrefix, StringComparison.Ordinal) ? c.Value[OAuthPrefix.Length..] : c.Value));

    /// <summary>The names of <paramref name="scopes"/>, in <see cref="All"/>'s order.</summary>
    public static IReadOnlyList<string> Names(ToolScope scopes) =>
        All.Where(name => scopes.HasFlag(ByName[name])).ToList();

    /// <summary>The names a connection's permissions have (C27.3), in the same order.</summary>
    public static string[] OAuthNames => [.. All.Select(name => OAuthPrefix + name)];

    /// <summary>What a member with <paramref name="role"/> may hold: everything with Edit, else Read.</summary>
    public static ToolScope AllowedFor(WorkspaceRole role) =>
        WorkspacePermissions.CanEditContent(role) ? Every : ToolScope.Read;

    /// <summary>What a key holding <paramref name="held"/> may use for a member with <paramref name="role"/> today.</summary>
    public static ToolScope Effective(ToolScope held, WorkspaceRole role) => held & AllowedFor(role);
}
