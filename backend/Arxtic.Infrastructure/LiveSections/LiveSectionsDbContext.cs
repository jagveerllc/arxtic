using System.Text.Json;
using Arxtic.Domain.LiveSections;
using Jagveer.Platform.Runtime.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Arxtic.Infrastructure.LiveSections;

/// <summary>
/// Live sections, what they read, the entries Add new items has seen, and suggestions (CONTRACTS C4, C11). New
/// tables, so names are snake_case and spelled out. Sections reference documents and sources in other contexts by id
/// only; deleting a document deletes its sections and suggestions through the documents code.
/// </summary>
public class LiveSectionsDbContext : DbContext
{
    public LiveSectionsDbContext(DbContextOptions<LiveSectionsDbContext> options) : base(options) { }

    public DbSet<LiveSection> Sections => Set<LiveSection>();
    public DbSet<LiveSectionInput> Inputs => Set<LiveSectionInput>();
    public DbSet<LiveSectionItem> Items => Set<LiveSectionItem>();
    public DbSet<Suggestion> Suggestions => Set<Suggestion>();
    public DbSet<SuggestionEdit> SuggestionEdits => Set<SuggestionEdit>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<WorkspaceTemplate> WorkspaceTemplates => Set<WorkspaceTemplate>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LiveSection>(builder =>
        {
            builder.ToTable("live_sections");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.Title).HasColumnName("title").HasMaxLength(LiveSection.MaxTitleLength).IsRequired();
            builder.Property(x => x.Instruction).HasColumnName("instruction").HasMaxLength(LiveSection.MaxInstructionLength).IsRequired();
            builder.Property(x => x.Mode).HasColumnName("mode").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.Changes).HasColumnName("changes").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.RhythmKind).HasColumnName("rhythm_kind").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.RhythmTime).HasColumnName("rhythm_time");
            builder.Property(x => x.RhythmWeekday).HasColumnName("rhythm_weekday").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.RhythmTimeZone).HasColumnName("rhythm_time_zone").HasMaxLength(100).IsRequired();
            builder.Property(x => x.AddPosition).HasColumnName("add_position").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.AiModel).HasColumnName("ai_model").HasMaxLength(LiveSection.MaxModelLength);
            builder.Property(x => x.Paused).HasColumnName("paused");
            builder.Property(x => x.PausedForLimit).HasColumnName("paused_for_limit");
            builder.Property(x => x.DetachedAt).HasColumnName("detached_at");
            builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.StaleReason).HasColumnName("stale_reason").HasMaxLength(LiveSection.MaxStaleReasonLength);
            builder.Property(x => x.PendingSuggestions).HasColumnName("pending_suggestions");
            builder.Property(x => x.RunStartedAt).HasColumnName("run_started_at");
            builder.Property(x => x.LastError).HasColumnName("last_error").HasMaxLength(LiveSection.MaxErrorLength);
            builder.Property(x => x.LastInputsHash).HasColumnName("last_inputs_hash").HasMaxLength(64);
            builder.Property(x => x.LastRunAt).HasColumnName("last_run_at");
            builder.Property(x => x.LastChangedAt).HasColumnName("last_changed_at");
            builder.Property(x => x.KeptAt).HasColumnName("kept_at");
            builder.Property(x => x.InputsChangedAt).HasColumnName("inputs_changed_at");
            builder.Property(x => x.InputsChangedBy).HasColumnName("inputs_changed_by").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.InputsChangedByUserId).HasColumnName("inputs_changed_by_user_id");
            builder.Property(x => x.DueAt).HasColumnName("due_at");
            builder.Property(x => x.UpstreamDepth).HasColumnName("upstream_depth");
            builder.Property(x => x.PlacedAt).HasColumnName("placed_at");
            builder.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            builder.Ignore(x => x.Rhythm);
            builder.Ignore(x => x.IsActive);
            builder.Ignore(x => x.State);

            // Two writers of one section (a run taking its pending change, a source check marking it) can't both win.
            builder.Property<uint>("Version").IsRowVersion();

            builder.HasMany(x => x.Inputs).WithOne().HasForeignKey(i => i.SectionId).OnDelete(DeleteBehavior.Cascade);
            builder.Navigation(x => x.Inputs).UsePropertyAccessMode(PropertyAccessMode.Field).HasField("_inputs");

            builder.HasIndex(x => x.DocumentId);
            builder.HasIndex(x => new { x.WorkspaceId, x.Status });
            // The rhythm sweep reads the sections whose change is due.
            builder.HasIndex(x => x.DueAt).HasFilter("due_at IS NOT NULL");
        });

        modelBuilder.Entity<LiveSectionInput>(builder =>
        {
            builder.ToTable("live_section_inputs");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.SectionId).HasColumnName("section_id");
            builder.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.SourceId).HasColumnName("source_id");
            builder.Property(x => x.UpstreamSectionId).HasColumnName("upstream_section_id");
            builder.Property(x => x.Enabled).HasColumnName("enabled");
            builder.Property(x => x.Position).HasColumnName("position");
            builder.Property(x => x.LastSnapshotId).HasColumnName("last_snapshot_id");
            builder.Property(x => x.LastSeenSnapshotId).HasColumnName("last_seen_snapshot_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Ignore(x => x.TargetId);

            // Deleting an upstream section removes the inputs that read it.
            builder.HasOne<LiveSection>().WithMany().HasForeignKey(x => x.UpstreamSectionId).OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(x => x.SourceId);
            builder.HasIndex(x => x.UpstreamSectionId);
            builder.ToTable(t => t.HasCheckConstraint("ck_live_section_inputs_target",
                "(source_id IS NOT NULL) <> (upstream_section_id IS NOT NULL)"));
        });

        modelBuilder.Entity<LiveSectionItem>(builder =>
        {
            builder.ToTable("live_section_items");
            builder.HasKey(x => new { x.SectionId, x.ItemKey });
            builder.Property(x => x.SectionId).HasColumnName("section_id");
            builder.Property(x => x.ItemKey).HasColumnName("item_key").HasMaxLength(LiveSectionItem.MaxKeyLength);
            builder.Property(x => x.SourceId).HasColumnName("source_id");
            builder.Property(x => x.Title).HasColumnName("title").HasMaxLength(LiveSectionItem.MaxTitleLength);
            builder.Property(x => x.Url).HasColumnName("url").HasMaxLength(LiveSectionItem.MaxUrlLength);
            builder.Property(x => x.PublishedAt).HasColumnName("published_at");
            builder.Property(x => x.State).HasColumnName("state").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.SuggestionId).HasColumnName("suggestion_id");
            builder.Property(x => x.FirstSeenAt).HasColumnName("first_seen_at");
            builder.Property(x => x.AddedAt).HasColumnName("added_at");
            builder.HasOne<LiveSection>().WithMany().HasForeignKey(x => x.SectionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Suggestion>(builder =>
        {
            builder.ToTable("suggestions");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.SectionId).HasColumnName("section_id");
            builder.Property(x => x.RunId).HasColumnName("run_id");
            builder.Property(x => x.AuthorKind).HasColumnName("author_kind").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.AuthorUserId).HasColumnName("author_user_id");
            builder.Property(x => x.AuthorName).HasColumnName("author_name").HasMaxLength(Suggestion.MaxAuthorNameLength).IsRequired();
            builder.Property(x => x.Summary).HasColumnName("summary").HasMaxLength(Suggestion.MaxSummaryLength).IsRequired();
            builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20);
            JsonList(builder.Property(x => x.Blocks)).HasColumnName("blocks");
            JsonList(builder.Property(x => x.AcceptedBlocks)).HasColumnName("accepted_blocks");
            JsonList(builder.Property(x => x.RejectedBlocks)).HasColumnName("rejected_blocks");
            builder.Property(x => x.Direct).HasColumnName("direct");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.ResolvedAt).HasColumnName("resolved_at");
            // Two people (or Accept all and a single accept, the orphan sweep, a run superseding it) can't both win.
            builder.Property<uint>("Version").IsRowVersion();
            builder.Property(x => x.ResolvedByUserId).HasColumnName("resolved_by_user_id");
            builder.Property(x => x.RejectReason).HasColumnName("reject_reason").HasConversion<string>().HasMaxLength(20);
            builder.Ignore(x => x.IsPending);
            builder.Ignore(x => x.AnyApplied);

            builder.HasMany(x => x.Edits).WithOne().HasForeignKey(e => e.SuggestionId).OnDelete(DeleteBehavior.Cascade);
            builder.Navigation(x => x.Edits).UsePropertyAccessMode(PropertyAccessMode.Field).HasField("_edits");
            // A deleted section's suggestions stay in the document, so they stay resolvable.
            builder.HasOne<LiveSection>().WithMany().HasForeignKey(x => x.SectionId).OnDelete(DeleteBehavior.SetNull);

            builder.HasIndex(x => new { x.DocumentId, x.Status });
            builder.HasIndex(x => new { x.SectionId, x.Status });
        });

        modelBuilder.Entity<SuggestionEdit>(builder =>
        {
            builder.ToTable("suggestion_edits");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.SuggestionId).HasColumnName("suggestion_id");
            builder.Property(x => x.Position).HasColumnName("position");
            builder.Property(x => x.Block).HasColumnName("block").HasMaxLength(100).IsRequired();
            builder.Property(x => x.Op).HasColumnName("op").HasMaxLength(20).IsRequired();
            builder.Property(x => x.Markdown).HasColumnName("markdown");
            builder.Property(x => x.Verdict).HasColumnName("verdict").HasConversion<string>().HasMaxLength(20);
            JsonList(builder.Property(x => x.Reasons)).HasColumnName("reasons");
            JsonList(builder.Property(x => x.Citations)).HasColumnName("citations");
            builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.ConflictReason).HasColumnName("conflict_reason").HasMaxLength(100);
            JsonList(builder.Property(x => x.Blocks)).HasColumnName("blocks");
        });

        modelBuilder.Entity<Notification>(builder =>
        {
            builder.ToTable("notifications");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.UserId).HasColumnName("user_id");
            builder.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.SectionId).HasColumnName("section_id");
            builder.Property(x => x.ThreadId).HasColumnName("thread_id");
            builder.Property(x => x.CommentId).HasColumnName("comment_id");
            builder.Property(x => x.SuggestionId).HasColumnName("suggestion_id");
            builder.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            builder.Property(x => x.Title).HasColumnName("title").HasMaxLength(Notification.MaxTitleLength).IsRequired();
            builder.Property(x => x.Body).HasColumnName("body").HasMaxLength(Notification.MaxBodyLength).IsRequired();
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.ReadAt).HasColumnName("read_at");
            // A deleted section's notifications go with it; a document's go with the document (explicitly).
            builder.HasOne<LiveSection>().WithMany().HasForeignKey(x => x.SectionId).OnDelete(DeleteBehavior.Cascade);
            builder.Ignore(x => x.Subject);
            // A person's inbox, across workspaces and shared documents (C23.2).
            builder.HasIndex(x => new { x.UserId, x.CreatedAt });
            builder.HasIndex(x => x.DocumentId);
            builder.HasIndex(x => x.ThreadId).HasFilter("thread_id IS NOT NULL");
        });

        // Projects' channels and the posts they owe (C47). Projects are in another context: by id only.
        modelBuilder.AddChannelTables();

        // A workspace's own templates (C14.1). Workspaces and documents are in other contexts: by id only.
        modelBuilder.Entity<WorkspaceTemplate>(builder =>
        {
            builder.ToTable("workspace_templates");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.Name).HasColumnName("name").HasMaxLength(WorkspaceTemplate.MaxNameLength).IsRequired();
            builder.Property(x => x.Description).HasColumnName("description").HasMaxLength(WorkspaceTemplate.MaxDescriptionLength).IsRequired();
            builder.Property(x => x.Brief).HasColumnName("brief");
            builder.Property(x => x.Content).HasColumnName("content").HasColumnType("jsonb").IsRequired();
            builder.Property(x => x.Sections).HasColumnName("sections").HasColumnType("jsonb").IsRequired();
            builder.Property(x => x.SourceDocumentId).HasColumnName("source_document_id");
            builder.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            builder.Ignore(x => x.Key);
            builder.HasIndex(x => new { x.WorkspaceId, x.CreatedAt });
        });
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>A read-only list stored as a jsonb array.</summary>
    private static PropertyBuilder<IReadOnlyList<T>> JsonList<T>(PropertyBuilder<IReadOnlyList<T>> property) =>
        property
            .HasColumnType("jsonb")
            .IsRequired()
            .HasConversion(
                list => JsonSerializer.Serialize(list, JsonOptions),
                json => JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? new List<T>(),
                new ValueComparer<IReadOnlyList<T>>(
                    (a, b) => a!.SequenceEqual(b!),
                    list => list.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)),
                    list => list.ToList()));
}
