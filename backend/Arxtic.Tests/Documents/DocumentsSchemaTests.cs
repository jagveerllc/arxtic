using Arxtic.Infrastructure.Documents;
using Arxtic.Tests.Database;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>
/// The collab service reads and writes these tables with SQL, so their names, column types and nullability are a
/// contract (CONTRACTS C4), checked here column by column.
/// </summary>
public class DocumentsSchemaTests
{
    private static readonly Dictionary<string, string[]> C4 = new()
    {
        ["documents"] =
        [
            "id uuid", "workspace_id uuid", "project_id uuid", "title text", "brief text null", "created_by_user_id uuid",
            "created_at timestamp with time zone", "updated_at timestamp with time zone",
            "last_edited_at timestamp with time zone null", "last_edited_by_user_id uuid null",
            "deleted_at timestamp with time zone null", "purging boolean", "restricted boolean",
            "template_key text null", "page_hidden_at timestamp with time zone null"
        ],
        ["document_states"] = ["document_id uuid", "state bytea", "updated_at timestamp with time zone"],
        ["document_projections"] =
        [
            "document_id uuid", "state_hash text", "projection jsonb", "markdown text", "plain_text text", "search_vector tsvector",
            "section_ids uuid[]", "word_count integer", "updated_at timestamp with time zone"
        ],
        ["document_versions"] =
        [
            "id uuid", "document_id uuid", "number integer", "state bytea", "content jsonb", "markdown text", "reason text",
            "name text null", "summary text null", "editor_user_ids uuid[]", "suggestion_id uuid null", "created_at timestamp with time zone"
        ],
        ["document_applied_changes"] =
        [
            "document_id uuid", "change_id uuid", "kind text", "mode text null", "applied_at timestamp with time zone", "user_id uuid null"
        ],
        ["document_files"] =
        [
            "id uuid", "workspace_id uuid", "document_id uuid null", "name text", "content_type text", "size_bytes bigint",
            "storage_key text null", "bytes bytea null", "created_by_user_id uuid", "created_at timestamp with time zone"
        ],
        // CONTRACTS C16.2: the API's alone.
        ["document_shares"] =
        [
            "id uuid", "document_id uuid", "workspace_id uuid", "user_id uuid", "access text", "source text", "link_id uuid null",
            "group_share_id uuid null", "created_by_user_id uuid", "created_at timestamp with time zone", "updated_at timestamp with time zone"
        ],
        // CONTRACTS C16.8: the API's alone.
        ["share_groups"] =
        [
            "id uuid", "workspace_id uuid", "name character varying(64)", "name_key character varying(64)", "created_by_user_id uuid",
            "created_at timestamp with time zone", "updated_at timestamp with time zone"
        ],
        ["share_group_members"] =
            ["group_id uuid", "user_id uuid", "workspace_id uuid", "added_at timestamp with time zone"],
        ["document_group_shares"] =
        [
            "id uuid", "document_id uuid", "workspace_id uuid", "group_id uuid", "access text", "created_by_user_id uuid",
            "created_at timestamp with time zone", "updated_at timestamp with time zone"
        ],
        ["document_invitations"] =
        [
            "id uuid", "document_id uuid", "address character varying(254)", "access text", "created_by_user_id uuid",
            "created_at timestamp with time zone", "expires_at timestamp with time zone"
        ],
        ["document_links"] =
        [
            "id uuid", "document_id uuid", "workspace_id uuid", "kind text", "token character varying(200)", "token_hash character varying(64)", "access text",
            "show_citations boolean", "show_waiting boolean", "expires_at timestamp with time zone null", "expiry_processed_at timestamp with time zone null",
            "created_by_user_id uuid", "created_at timestamp with time zone", "updated_at timestamp with time zone",
            "revoked_at timestamp with time zone null", "settings_version integer"
        ],
        // CONTRACTS C42.4: the worker's EmbedSweep alone.
        ["section_embeds"] =
        [
            "document_id uuid", "block_id character varying(100)", "section_id uuid", "workspace_id uuid", "source_document_id uuid null",
            "first_seen_at timestamp with time zone", "last_seen_at timestamp with time zone"
        ],
        // CONTRACTS C42.8: the API's alone.
        ["live_values"] = ["document_id uuid", "section_id uuid"],
        // CONTRACTS C12.1: the API's alone.
        ["document_stars"] = ["user_id uuid", "document_id uuid", "workspace_id uuid", "starred_at timestamp with time zone"],
        ["document_visits"] = ["user_id uuid", "document_id uuid", "workspace_id uuid", "visited_at timestamp with time zone"],
        // CONTRACTS C12.2: the API's and the worker's ReviewReminderSweep alone.
        ["document_reviews"] =
        [
            "document_id uuid", "workspace_id uuid", "owner_user_id uuid null", "owner_since timestamp with time zone null",
            "interval_days integer null", "verified_at timestamp with time zone null", "verified_by_user_id uuid null",
            "reminded_due_at timestamp with time zone null", "reminded_stage text null", "created_at timestamp with time zone",
            "updated_at timestamp with time zone"
        ],
        ["document_verifications"] =
        [
            "id uuid", "document_id uuid", "workspace_id uuid", "user_id uuid", "note character varying(500) null",
            "verified_at timestamp with time zone"
        ],
        ["project_review_settings"] = ["project_id uuid", "workspace_id uuid", "interval_days integer null", "weekly_checks boolean", "updated_at timestamp with time zone"],
        // CONTRACTS C12.4: the API's and the worker's WeeklyReportSweep alone.
        ["weekly_reports"] =
        [
            "document_id uuid", "weekday text", "time time without time zone", "time_zone text", "reader_user_ids uuid[]",
            "next_at timestamp with time zone", "told_version_id uuid null"
        ],
        ["document_embeddings"] =
        [
            "document_id uuid", "model character varying(200)", "dims integer", "changed_at timestamp with time zone", "failures integer",
            "retry_at timestamp with time zone null"
        ],
        ["document_passages"] = ["document_id uuid", "index integer", "hash character varying(64)", "block_ids text[]", "embedding bytea"]
    };

    [Fact]
    public void Tables_AndColumns_MatchC4()
    {
        var model = Model();

        model.Tables.Select(t => t.Name).Should().BeEquivalentTo(C4.Keys);
        foreach (var table in model.Tables)
            table.Columns.Select(c => $"{c.Name} {c.StoreType}{(c.IsNullable ? " null" : "")}")
                .Should().BeEquivalentTo(C4[table.Name], $"{table.Name} is shared with the collab service");
    }

    [Fact]
    public void ContentTables_AreDeletedWithTheirDocument()
    {
        var model = Model();

        foreach (var table in new[]
                 {
                     "document_states", "document_projections", "document_versions", "document_applied_changes", "document_files", "section_embeds",
                     "document_stars", "document_visits", "document_reviews", "document_verifications", "document_embeddings", "document_passages",
                     "document_invitations", "live_values", "weekly_reports"
                 })
        {
            var foreignKey = model.Tables.Single(t => t.Name == table).ForeignKeyConstraints.Should().ContainSingle().Subject;
            foreignKey.PrincipalTable.Name.Should().Be("documents");
            foreignKey.Columns.Select(c => c.Name).Should().Equal("document_id");
            foreignKey.OnDeleteAction.Should().Be(ReferentialAction.Cascade);
        }
    }

    [Fact]
    public void AppliedChanges_AreKeyedByDocumentChangeAndKind()
    {
        var key = Model().Tables.Single(t => t.Name == "document_applied_changes").PrimaryKey!;

        key.Columns.Select(c => c.Name).Should().Equal("document_id", "change_id", "kind");
    }

    [Fact]
    public void Indexes_CoverSearchVersionNumbersAndListing()
    {
        var model = Model();

        var projections = model.Tables.Single(t => t.Name == "document_projections").Indexes.ToList();
        projections.Select(i => string.Join(",", i.Columns.Select(c => c.Name))).Should().BeEquivalentTo("search_vector", "updated_at,document_id");
        var search = projections.Single(i => i.Columns.Count == 1);
        search.MappedIndexes.Single()["Npgsql:IndexMethod"].Should().Be("GIN");
        var numbers = model.Tables.Single(t => t.Name == "document_versions").Indexes.Should().ContainSingle().Subject;
        numbers.IsUnique.Should().BeTrue();
        numbers.Columns.Select(c => c.Name).Should().Equal("document_id", "number");
        model.Tables.Single(t => t.Name == "documents").Indexes.Select(i => string.Join(",", i.Columns.Select(c => c.Name)))
            .Should().BeEquivalentTo("workspace_id,updated_at", "project_id", "deleted_at", "workspace_id");
    }

    private static IRelationalModel Model()
    {
        using var context = MigrationModelTests.CreateDesignTimeContext(typeof(DocumentsDbContext));
        return context.GetService<IDesignTimeModel>().Model.GetRelationalModel();
    }
}
