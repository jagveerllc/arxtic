using System.Text.RegularExpressions;
using Arxtic.Infrastructure.Database;
using Arxtic.Tests.Database;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Arxtic.Tests.Workspaces;

/// <summary>
/// Keeps the erasers (<c>WorkspaceContentEraser</c>, <c>TeamEraser</c>, <c>AccountEraser</c>; docs/workspaces.md
/// "Account deletion" and "Team deletion") in step with the eleven models: every table says how its rows go when the
/// workspace they belong to is erased, and every column that names a person says what account erasure does with it. A
/// new table or column fails here until it is covered by an eraser (and listed), or listed as a reviewed exception. The
/// PostgreSQL deletion tests then check, from the same lists, that no row they made still holds an erased workspace or
/// person (<see cref="ErasureCoverage.LeftoversOfWorkspaceAsync"/>, <see cref="ErasureCoverage.LeftoversOfPersonAsync"/>).
/// </summary>
public sealed class ErasureCoverageTests
{
    [Fact]
    public void EveryTable_SaysHowItsRowsGoWithTheirWorkspace()
    {
        var tables = ErasureCoverage.Model().Select(t => t.Name).ToList();

        tables.Except(ErasureCoverage.Tables.Keys).Should().BeEmpty(
            "every table needs a rule in ErasureCoverage.Tables: erase it with its workspace (WorkspaceContentEraser, or " +
            "DocumentPurge for a document's rows, or an ON DELETE CASCADE foreign key), or say why it holds nothing of one");
        ErasureCoverage.Tables.Keys.Except(tables).Should().BeEmpty("a rule for a table that no longer exists");
    }

    [Fact]
    public void EveryColumnThatNamesAPerson_SaysWhatAccountErasureDoesWithIt()
    {
        var columns = ErasureCoverage.Model()
            .SelectMany(t => t.Columns.Where(c => ErasureCoverage.NamesAPerson(c.Name)).Select(c => $"{t.Name}.{c.Name}"))
            .ToList();

        columns.Except(ErasureCoverage.PersonColumns.Keys).Should().BeEmpty(
            "every column that holds a user's ID, subject or email needs a rule in ErasureCoverage.PersonColumns: " +
            "AccountEraser deletes the row or clears the value, or it is kept for a reason (a Team keeps what they wrote)");
        ErasureCoverage.PersonColumns.Keys.Except(columns).Should().BeEmpty("a rule for a column that no longer exists");
    }

    [Fact]
    public void TablesErasedThroughAParent_HaveACascadingForeignKeyToIt()
    {
        var model = ErasureCoverage.Model().ToDictionary(t => t.Name);
        foreach (var (table, rule) in ErasureCoverage.Tables.Where(r => r.Value.CascadeFrom is not null))
        {
            model[table].ForeignKeyConstraints
                .Where(fk => fk.OnDeleteAction == ReferentialAction.Cascade)
                .Select(fk => fk.PrincipalTable.Name)
                .Should().Contain(rule.CascadeFrom!, $"{table} goes with its {rule.CascadeFrom} row");
        }
    }

    [Fact]
    public void TablesErasedByTheirWorkspaceColumn_HaveOne()
    {
        var model = ErasureCoverage.Model().ToDictionary(t => t.Name);
        foreach (var (table, _) in ErasureCoverage.Tables.Where(r => r.Value.Kind == ErasureCoverage.Kind.ByWorkspace))
            model[table].Columns.Select(c => c.Name).Should().Contain(c => ErasureCoverage.NamesAWorkspace(c), table);
    }
}

/// <summary>
/// The reviewed inventory of what erasure does with every table and every column that names a person (see
/// <see cref="ErasureCoverageTests"/>), with helpers that find rows an erasure left behind.
/// </summary>
public static partial class ErasureCoverage
{
    public enum Kind
    {
        /// <summary>Deleted by its workspace column (WorkspaceContentEraser; memberships by TeamEraser).</summary>
        ByWorkspace,

        /// <summary>Deleted with its document, explicitly (DocumentPurge: live sections, suggestions, runs, jobs, comments).</summary>
        WithDocument,

        /// <summary>Deleted with its parent row by an ON DELETE CASCADE foreign key.</summary>
        Cascade,

        /// <summary>Deleted by what it targets or belongs to, explicitly (a source's or an archive's jobs, a project's sources).</summary>
        ByParent,

        /// <summary>The workspace row itself: a Team's stays (its slug stays taken), a deleted account's Personal one goes.</summary>
        WorkspaceRow,

        /// <summary>Holds nothing of a workspace (a person's own rows, cursors, dedupe keys).</summary>
        NotAWorkspaces
    }

    public sealed record TableRule(Kind Kind, string How, string? CascadeFrom = null);

    public enum PersonKind
    {
        /// <summary>AccountEraser deletes the row.</summary>
        Deleted,

        /// <summary>AccountEraser clears the value (or rewrites the text that names them) and keeps the row.</summary>
        Cleared,

        /// <summary>Kept, with the reason; the ID resolves to nobody once the user is gone.</summary>
        Kept
    }

    public sealed record PersonRule(PersonKind Kind, string How);

    private static TableRule ByWorkspace(string how = "WorkspaceContentEraser") => new(Kind.ByWorkspace, how);
    private static TableRule WithDocument(string how) => new(Kind.WithDocument, how);
    private static TableRule Cascade(string parent) => new(Kind.Cascade, $"ON DELETE CASCADE from {parent}", parent);
    private static TableRule ByParent(string how) => new(Kind.ByParent, how);
    private static TableRule NotAWorkspaces(string why) => new(Kind.NotAWorkspaces, why);

    /// <summary>Every table, and how its rows go when the workspace they belong to is erased.</summary>
    public static readonly IReadOnlyDictionary<string, TableRule> Tables = new Dictionary<string, TableRule>
    {
        // Archives, assistant
        ["archives"] = ByWorkspace("WorkspaceContentEraser, with their zips; a running one is waited for"),
        ["archive_chunks"] = Cascade("archives"),
        ["assistant_runs"] = ByWorkspace(),
        // Collaboration
        ["comment_threads"] = ByWorkspace("WorkspaceContentEraser, and DocumentPurge with their document"),
        ["comments"] = Cascade("comment_threads"),
        ["comment_mentions"] = Cascade("comments"),
        ["comment_reactions"] = Cascade("comments"),
        ["document_mentions"] = WithDocument("DocumentPurge (comments' DeleteByDocumentAsync)"),
        ["sweep_cursors"] = NotAWorkspaces("where a sweep reads on"),
        // Documents
        ["documents"] = WithDocument("DocumentPurge, every document of the workspace, the trash's too"),
        ["document_applied_changes"] = Cascade("documents"),
        ["document_embeddings"] = Cascade("documents"),
        ["document_files"] = ByWorkspace("WorkspaceContentEraser, objects first; a document's also cascade"),
        ["document_group_shares"] = Cascade("documents"),
        ["document_invitations"] = Cascade("documents"),
        ["document_links"] = Cascade("documents"),
        ["document_passages"] = Cascade("documents"),
        ["document_projections"] = Cascade("documents"),
        ["document_reviews"] = Cascade("documents"),
        ["document_shares"] = Cascade("documents"),
        ["document_stars"] = Cascade("documents"),
        ["document_states"] = Cascade("documents"),
        ["document_verifications"] = Cascade("documents"),
        ["document_versions"] = Cascade("documents"),
        ["document_visits"] = Cascade("documents"),
        ["live_values"] = Cascade("documents"),
        ["project_review_settings"] = ByWorkspace(),
        ["weekly_reports"] = Cascade("documents"),
        ["section_embeds"] = ByWorkspace("WorkspaceContentEraser; also ON DELETE CASCADE from documents"),
        ["share_groups"] = ByWorkspace(),
        ["share_group_members"] = Cascade("share_groups"),
        // Live sections
        ["live_sections"] = WithDocument("DocumentPurge (DocumentLiveSections)"),
        ["live_section_inputs"] = Cascade("live_sections"),
        ["live_section_items"] = Cascade("live_sections"),
        ["suggestions"] = WithDocument("DocumentPurge, by document"),
        ["suggestion_edits"] = Cascade("suggestions"),
        ["notifications"] = ByWorkspace("WorkspaceContentEraser, and DocumentPurge by document"),
        ["Channels"] = ByParent("WorkspaceContentEraser, by project"),
        ["ChannelPosts"] = Cascade("Channels"),
        ["workspace_templates"] = ByWorkspace(),
        // Pipeline
        ["UpdateJobs"] = ByParent("by target: a section's with its document (DocumentPurge), a source's, " +
                                  "snapshot's or archive's by WorkspaceContentEraser; a running one is waited for"),
        ["section_runs"] = WithDocument("DocumentPurge, with their sections"),
        ["section_deletion_ledger"] = WithDocument("DocumentPurge, with their sections' runs"),
        ["document_deletion_ledger"] = WithDocument("DocumentPurge"),
        // Projects and sources
        ["Projects"] = ByWorkspace(),
        ["Sources"] = ByParent("WorkspaceContentEraser, by project"),
        ["source_snapshots"] = Cascade("Sources"),
        ["source_hooks"] = Cascade("Sources"),
        ["inbound_addresses"] = Cascade("Sources"),
        ["inbound_messages"] = Cascade("Sources"),
        ["hook_deliveries"] = NotAWorkspaces("providers' delivery IDs, for deduplication only; pruned"),
        ["OutsideAccounts"] = ByParent("WorkspaceContentEraser, by project, their sign-ins given back first"),
        // Retrieval
        ["snapshot_embeddings"] = ByWorkspace(),
        ["source_chunks"] = ByWorkspace(),
        ["model_call_counts"] = ByWorkspace(),
        // Users, workspaces
        ["DownloadUsage"] = ByParent("WorkspaceContentEraser, by the workspace's ID in Accounts"),
        ["Users"] = NotAWorkspaces("a person's; AccountEraser deletes theirs"),
        ["DeletedAccounts"] = NotAWorkspaces("refuses a deleted person's older tokens"),
        ["PushDevices"] = NotAWorkspaces("a person's phones and computers; the shared worker deletes them with the account"),
        ["PushPosts"] = NotAWorkspaces("what waits for a device, or went to it in the last hour"),
        ["FeedCursors"] = NotAWorkspaces("how far Accounts' lists were read"),
        ["UsageSettlements"] = NotAWorkspaces("what Accounts still has to confirm, by reservation"),
        ["WorkspaceAddresses"] = NotAWorkspaces("where a workspace was before its handle changed; the shared worker deletes them with it"),
        ["AgentKeys"] = NotAWorkspaces("someone's API keys; the shared worker deletes them with the account or the Team, and once they left it"),
        ["PlanEnds"] = NotAWorkspaces("when to ask Accounts about a person's plans"),
        ["Workspaces"] = new(Kind.WorkspaceRow, "a Team's row stays, deleted and erased; a Personal one goes when its content has"),
        ["workspace_activity"] = ByWorkspace(),
        ["WorkspaceMembers"] = ByWorkspace("TeamEraser; AccountEraser deletes the person's")
    };

    private static PersonRule Deleted(string how = "AccountEraser deletes their rows") => new(PersonKind.Deleted, how);
    private static PersonRule Cleared(string how) => new(PersonKind.Cleared, how);
    private static PersonRule Kept(string why) => new(PersonKind.Kept, why);

    private const string Authorship = "a Team keeps what they did, shown as by an unknown user or a former member";

    /// <summary>Every column that names a person (a user ID, a subject, an email), and what account erasure does with it.</summary>
    public static readonly IReadOnlyDictionary<string, PersonRule> PersonColumns = new Dictionary<string, PersonRule>
    {
        ["archives.requested_by_user_id"] = Deleted("AccountEraser deletes the archives they asked for, with their zips; a running one is waited for"),
        ["assistant_runs.user_id"] = Deleted(),
        ["comments.author_user_id"] = Kept(Authorship),
        ["comment_mentions.user_id"] = Deleted(),
        ["comment_reactions.user_id"] = Deleted(),
        ["comment_threads.assigned_to_user_id"] = Cleared("unassigned, with who assigned it and when"),
        ["comment_threads.assigned_by_user_id"] = Kept(Authorship + " (cleared with the assignee when it was them)"),
        ["comment_threads.created_by_user_id"] = Kept(Authorship),
        ["comment_threads.resolved_by_user_id"] = Kept(Authorship),
        ["document_mentions.user_id"] = Deleted(),
        ["documents.created_by_user_id"] = Kept(Authorship),
        ["documents.last_edited_by_user_id"] = Kept(Authorship),
        ["document_applied_changes.user_id"] = Kept(Authorship),
        ["document_files.created_by_user_id"] = Kept(Authorship),
        ["document_group_shares.created_by_user_id"] = Kept(Authorship),
        ["document_invitations.created_by_user_id"] = Deleted("AccountEraser deletes the open invitations they sent"),
        ["document_links.created_by_user_id"] = Kept(Authorship + ": a link is the document's setting"),
        ["document_reviews.owner_user_id"] = Cleared("the document keeps its review, with nobody to remind"),
        ["document_reviews.verified_by_user_id"] = Kept(Authorship),
        ["document_shares.user_id"] = Deleted("AccountEraser deletes the shares to them"),
        ["document_shares.created_by_user_id"] = Kept(Authorship),
        ["document_stars.user_id"] = Deleted(),
        ["document_verifications.user_id"] = Kept(Authorship),
        ["document_visits.user_id"] = Deleted(),
        ["share_groups.created_by_user_id"] = Kept(Authorship),
        ["share_group_members.user_id"] = Deleted(),
        ["live_sections.created_by_user_id"] = Kept(Authorship),
        ["live_sections.inputs_changed_by_user_id"] = Kept(Authorship),
        ["notifications.user_id"] = Deleted(),
        ["notifications.actor_user_id"] = Deleted(
            "AccountEraser deletes the notifications they or their agents caused: their text names them (a section's older " +
            "\"changes waiting\" without an actor is found by its section and the words of their agent's suggestion there)"),
        ["suggestions.author_user_id"] = Kept(Authorship + "; the name the row keeps becomes \"A former member\""),
        ["suggestions.resolved_by_user_id"] = Kept(Authorship),
        ["workspace_templates.created_by_user_id"] = Kept(Authorship),
        ["UpdateJobs.RequestedByUserId"] = Cleared("cleared: usage goes to an Owner, as for a member who left"),
        ["Projects.CreatedByUserId"] = Kept(Authorship),
        ["source_hooks.created_by_user_id"] = Kept(Authorship),
        ["OutsideAccounts.ConnectedBy"] = Deleted("AccountEraser removes the accounts they connected and gives their sign-ins back"),
        ["DeletedAccounts.Subject"] = Kept("refuses their older tokens"),
        ["PushDevices.Subject"] = Deleted("the shared worker deletes them with the account"),
        ["WorkspaceAddresses.Subject"] = Kept("the shared worker deletes them after AccountEraser"),
        ["AgentKeys.Subject"] = Deleted("the shared worker deletes them with the account"),
        ["PlanEnds.Subject"] = Kept("the shared worker deletes them after AccountEraser"),
        ["Users.Sub"] = Deleted("AccountEraser deletes the user last"),
        ["Users.Email"] = Deleted("AccountEraser deletes the user last"),
        ["workspace_activity.actor_user_id"] = Cleared("cleared: \"a former member\"; entries about their API keys and accounts go"),
        ["workspace_activity.person_user_id"] = Cleared("cleared: \"a former member\""),
        ["WorkspaceMembers.UserId"] = Deleted()
    };

    public static bool NamesAWorkspace(string column) => column is "workspace_id" or "WorkspaceId";

    public static bool NamesAPerson(string column) => PersonColumn().IsMatch(column);

    [GeneratedRegex("(^|_)user_id$|UserId$|^ConnectedBy$|^sub$|^Sub$|^Subject$|^email$|^Email$|^Owner$|^Source$|^Target$")]
    private static partial Regex PersonColumn();

    /// <summary>The tables of all twelve contexts, from their design-time models.</summary>
    public static IReadOnlyList<ITable> Model()
    {
        var tables = new List<ITable>();
        foreach (var contextType in MigrationModelTests.ContextTypes)
        {
            using var context = MigrationModelTests.CreateDesignTimeContext(contextType);
            tables.AddRange(context.GetService<IDesignTimeModel>().Model.GetRelationalModel().Tables);
        }
        return tables;
    }

    /// <summary>
    /// "table.column: n" for every row that still holds <paramref name="workspaceId"/> in a column that names a
    /// workspace, in every table; and the workspace's own row when
    /// <paramref name="rowGone"/> (a deleted account's Personal workspace).
    /// </summary>
    public static async Task<IReadOnlyList<string>> LeftoversOfWorkspaceAsync(TemporaryDatabase database, Guid workspaceId, bool rowGone = false)
    {
        var left = new List<string>();
        foreach (var table in Model())
        {
            foreach (var column in table.Columns.Where(c => NamesAWorkspace(c.Name)))
            {
                var count = await database.ScalarAsync($"SELECT count(*) FROM \"{table.Name}\" WHERE \"{column.Name}\" = '{workspaceId}'");
                if (count > 0)
                    left.Add($"{table.Name}.{column.Name}: {count}");
            }
        }
        if (rowGone && await database.ScalarAsync($"SELECT count(*) FROM \"Workspaces\" WHERE \"Id\" = '{workspaceId}'") > 0)
            left.Add("Workspaces.Id: 1");
        return left;
    }

    /// <summary>
    /// "table.column: n" for every row that still holds <paramref name="userId"/> in a column account erasure deletes or
    /// clears (and the user row itself).
    /// </summary>
    public static async Task<IReadOnlyList<string>> LeftoversOfPersonAsync(TemporaryDatabase database, Guid userId)
    {
        var left = new List<string>();
        foreach (var table in Model())
        {
            foreach (var column in table.Columns.Where(c => c.StoreType == "uuid" && NamesAPerson(c.Name)))
            {
                if (PersonColumns[$"{table.Name}.{column.Name}"].Kind == PersonKind.Kept)
                    continue;
                var count = await database.ScalarAsync($"SELECT count(*) FROM \"{table.Name}\" WHERE \"{column.Name}\" = '{userId}'");
                if (count > 0)
                    left.Add($"{table.Name}.{column.Name}: {count}");
            }
        }
        if (await database.ScalarAsync($"SELECT count(*) FROM \"Users\" WHERE \"Id\" = '{userId}'") > 0)
            left.Add("Users.Id: 1");
        return left;
    }
}
