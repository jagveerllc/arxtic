using Arxtic.Domain.Workspaces;

namespace Arxtic.Tests.TestSupport;

/// <summary>Workspaces as Accounts describes them: entries of the <c>workspaces</c> claim, and the app's copy of one.</summary>
public static class TestWorkspaces
{
    /// <summary>Every feature and no limits.</summary>
    public const string Everything = """
        {"tier":"team","features":["agents","ai","public_pages","source_hooks"],"limits":{},"unlimited":["guests","live_sections","members","min_check_interval","monthly_delivery_mb","projects","storage_mb"]}
        """;

    /// <summary><see cref="Everything"/>, in a workspace of who runs the installation.</summary>
    public static readonly string UnlimitedUsage = Everything.Replace("\"storage_mb\"]", "\"storage_mb\",\"usage\"]");

    /// <summary>No features and no limits.</summary>
    public const string NoFeatures = """
        {"tier":"free","features":[],"limits":{},"unlimited":["guests","live_sections","members","min_check_interval","monthly_delivery_mb","projects","storage_mb"]}
        """;

    /// <summary>Every feature but this one, and no limits.</summary>
    public static string Without(string feature) => Everything.Replace($"\"{feature}\",", "").Replace($",\"{feature}\"]", "]");

    /// <summary>Every feature and one limit.</summary>
    public static string Limited(string limit, int max) => Limited(Everything, limit, max);

    public static string Limited(string plan, string limit, int max) =>
        plan.Replace($"\"{limit}\",", "").Replace($",\"{limit}\"]", "]").Replace("\"limits\":{}", $"\"limits\":{{\"{limit}\":{max}}}");

    /// <summary>The claim with these entries.</summary>
    public static string Claim(params string[] entries) => $"[{string.Join(',', entries)}]";

    /// <summary>A Team's entry. Its id in Accounts is <c>ws_&lt;slug&gt;</c>.</summary>
    public static string TeamEntry(string slug = "acme", string role = "owner", string plan = Everything, long revision = 1) =>
        Entry("team", $"ws_{slug}", slug, Name(slug), role, plan, revision);

    /// <summary>The entry of a person's own workspace.</summary>
    public static string PersonalEntry(string slug, string plan = Everything, long revision = 1) =>
        Entry("personal", $"ws_{slug}", slug, Name(slug), "owner", plan, revision);

    /// <summary>Any entry. Without a <paramref name="plan"/> the workspace doesn't have Arxtic.</summary>
    public static string Entry(string kind, string id, string slug, string name, string role, string? plan, long revision) => $$"""
        { "id": "{{id}}", "slug": "{{slug}}", "name": "{{name}}", "kind": "{{kind}}", "role": "{{role}}", "v": {{revision}},
          "products": { {{(plan is null ? "" : $"\"arxtic\": {plan}")}} } }
        """;

    /// <summary>The app's copy of a Team.</summary>
    public static Workspace Team(string name = "Acme", string? slug = null, string? plan = Everything) =>
        Copy(WorkspaceKind.Team, name, slug, plan);

    /// <summary>The app's copy of a person's own workspace.</summary>
    public static Workspace Personal(string name = "Owner", string? slug = null, string? plan = Everything) =>
        Copy(WorkspaceKind.Personal, name, slug, plan);

    /// <summary>Gives the app's copy another plan, as a newer claim would. Null: the workspace no longer has Arxtic.</summary>
    public static void SetPlan(Workspace workspace, string? plan) =>
        workspace.Update(workspace.Name, workspace.Slug, plan, workspace.Revision + 1);

    private static Workspace Copy(WorkspaceKind kind, string name, string? slug, string? plan)
    {
        slug ??= name.ToLowerInvariant().Replace(' ', '-');
        return new Workspace($"ws_{slug}", kind, name, slug, plan, revision: 1);
    }

    private static string Name(string slug) => char.ToUpperInvariant(slug[0]) + slug[1..];
}
