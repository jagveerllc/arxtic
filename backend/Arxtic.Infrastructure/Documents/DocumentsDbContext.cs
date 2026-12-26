using Arxtic.Domain.Documents;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;

namespace Arxtic.Infrastructure.Documents;

/// <summary>
/// Documents and the tables the collab service shares (CONTRACTS C4). Unlike the older contexts, table and column
/// names are snake_case and spelled out here, because the collab service reads and writes them with SQL:
/// <list type="bullet">
/// <item><c>documents</c>: the API; the collab service updates only <c>last_edited_at</c> and
/// <c>last_edited_by_user_id</c>.</item>
/// <item><c>document_states</c>, <c>document_projections</c>, <c>document_versions</c>,
/// <c>document_applied_changes</c>: the collab service writes them; the API reads the first three and deletes all of
/// them with their document.</item>
/// <item><c>document_files</c>, <c>document_shares</c>, <c>document_links</c>: the API.</item>
/// <item><c>share_groups</c>, <c>share_group_members</c>, <c>document_group_shares</c>: the API, groups people share
/// with (CONTRACTS C16.8).</item>
/// <item><c>section_embeds</c>: the worker's <c>EmbedSweep</c> (CONTRACTS C42.4).</item>
/// <item><c>live_values</c>: what members put in a document (CONTRACTS C42.8).</item>
/// <item><c>document_stars</c>, <c>document_visits</c>: the API, each person's starred and recent documents (CONTRACTS
/// C12.1).</item>
/// <item><c>document_reviews</c>, <c>document_verifications</c>, <c>project_review_settings</c>: the API, and the
/// worker's review sweep (CONTRACTS C12.2).</item>
/// <item><c>weekly_reports</c>: the API, and the worker's <c>WeeklyReportSweep</c> (CONTRACTS C12.4).</item>
/// <item><c>document_embeddings</c>, <c>document_passages</c>: the worker's <c>DocumentEmbeddingSweep</c> (CONTRACTS
/// C43.5).</item>
/// </list>
/// </summary>
public class DocumentsDbContext : DbContext
{
    /// <summary>The <c>tsvector</c> the collab service writes for search; not on the entity.</summary>
    public const string SearchVectorProperty = "SearchVector";

    public DocumentsDbContext(DbContextOptions<DocumentsDbContext> options) : base(options) { }

    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentState> States => Set<DocumentState>();
    public DbSet<DocumentProjection> Projections => Set<DocumentProjection>();
    public DbSet<DocumentVersion> Versions => Set<DocumentVersion>();
    public DbSet<DocumentFile> Files => Set<DocumentFile>();
    public DbSet<DocumentShare> Shares => Set<DocumentShare>();
    public DbSet<ShareGroup> ShareGroups => Set<ShareGroup>();
    public DbSet<ShareGroupMember> ShareGroupMembers => Set<ShareGroupMember>();
    public DbSet<DocumentGroupShare> GroupShares => Set<DocumentGroupShare>();
    public DbSet<DocumentLink> Links => Set<DocumentLink>();
    public DbSet<DocumentInvitation> Invitations => Set<DocumentInvitation>();
    public DbSet<SectionEmbed> SectionEmbeds => Set<SectionEmbed>();
    public DbSet<LiveValue> LiveValues => Set<LiveValue>();
    public DbSet<DocumentStar> Stars => Set<DocumentStar>();
    public DbSet<DocumentVisit> Visits => Set<DocumentVisit>();
    public DbSet<DocumentReview> Reviews => Set<DocumentReview>();
    public DbSet<WeeklyReport> WeeklyReports => Set<WeeklyReport>();
    public DbSet<DocumentVerification> Verifications => Set<DocumentVerification>();
    public DbSet<DocumentEmbedding> Embeddings => Set<DocumentEmbedding>();
    public DbSet<DocumentPassage> Passages => Set<DocumentPassage>();
    public DbSet<ProjectReviewSettings> ProjectReviewSettings => Set<ProjectReviewSettings>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Search compares the spelling of words with it (DocumentSearch).
        modelBuilder.HasPostgresExtension("fuzzystrmatch");

        modelBuilder.Entity<Document>(builder =>
        {
            builder.ToTable("documents");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.ProjectId).HasColumnName("project_id");
            builder.Property(x => x.Title).HasColumnName("title").IsRequired();
            builder.Property(x => x.Brief).HasColumnName("brief");
            builder.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            builder.Property(x => x.LastEditedAt).HasColumnName("last_edited_at");
            builder.Property(x => x.LastEditedByUserId).HasColumnName("last_edited_by_user_id");
            builder.Property(x => x.Restricted).HasColumnName("restricted").HasDefaultValue(false);
            // Restore and permanent deletion must still see the same trash event and claim at save.
            builder.Property(x => x.DeletedAt).HasColumnName("deleted_at").IsConcurrencyToken();
            builder.Property(x => x.Purging).HasColumnName("purging").HasDefaultValue(false).IsConcurrencyToken();
            builder.ToTable(t => t.HasCheckConstraint("ck_documents_purging", "NOT purging OR deleted_at IS NOT NULL"));
            builder.Property(x => x.TemplateKey).HasColumnName("template_key");
            builder.Property(x => x.PageHiddenAt).HasColumnName("page_hidden_at");
            builder.Ignore(x => x.IsTrashed);

            builder.HasIndex(x => new { x.WorkspaceId, x.UpdatedAt });
            builder.HasIndex(x => x.ProjectId);
            // Stalled permanent deletions (DocumentPurgeSweep): a few rows at most.
            builder.HasIndex(x => x.DeletedAt).HasFilter("deleted_at IS NOT NULL");
            // Every list of a workspace's documents asks which of them someone can't see.
            builder.HasIndex(x => x.WorkspaceId).HasFilter("restricted");
        });

        modelBuilder.Entity<DocumentState>(builder =>
        {
            builder.ToTable("document_states");
            builder.HasKey(x => x.DocumentId);
            builder.Property(x => x.DocumentId).HasColumnName("document_id").ValueGeneratedNever();
            builder.Property(x => x.State).HasColumnName("state").IsRequired();
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            builder.HasOne<Document>().WithOne().HasForeignKey<DocumentState>(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentProjection>(builder =>
        {
            builder.ToTable("document_projections");
            builder.HasKey(x => x.DocumentId);
            builder.Property(x => x.DocumentId).HasColumnName("document_id").ValueGeneratedNever();
            builder.Property(x => x.StateHash).HasColumnName("state_hash").IsRequired();
            builder.Property(x => x.ProjectionJson).HasColumnName("projection").HasColumnType("jsonb").IsRequired();
            builder.Property(x => x.Markdown).HasColumnName("markdown").IsRequired();
            builder.Property(x => x.PlainText).HasColumnName("plain_text").IsRequired();
            builder.Property<NpgsqlTsVector>(SearchVectorProperty).HasColumnName("search_vector").IsRequired();
            builder.Property(x => x.SectionIds).HasColumnName("section_ids").IsRequired();
            builder.Property(x => x.WordCount).HasColumnName("word_count");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            builder.HasIndex(SearchVectorProperty).HasMethod("GIN");
            builder.HasIndex(x => new { x.UpdatedAt, x.DocumentId });
            builder.HasOne<Document>().WithOne().HasForeignKey<DocumentProjection>(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentEmbedding>(builder =>
        {
            builder.ToTable("document_embeddings");
            builder.HasKey(x => x.DocumentId);
            builder.Property(x => x.DocumentId).HasColumnName("document_id").ValueGeneratedNever();
            builder.Property(x => x.Model).HasColumnName("model").HasMaxLength(200);
            builder.Property(x => x.Dims).HasColumnName("dims");
            builder.Property(x => x.ChangedAt).HasColumnName("changed_at");
            builder.Property(x => x.Failures).HasColumnName("failures");
            builder.Property(x => x.RetryAt).HasColumnName("retry_at");
            builder.HasOne<Document>().WithOne().HasForeignKey<DocumentEmbedding>(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentPassage>(builder =>
        {
            builder.ToTable("document_passages");
            builder.HasKey(x => new { x.DocumentId, x.Index });
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.Index).HasColumnName("index");
            builder.Property(x => x.Hash).HasColumnName("hash").HasMaxLength(64);
            builder.Property(x => x.BlockIds).HasColumnName("block_ids");
            builder.Property(x => x.Embedding).HasColumnName("embedding");
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentVersion>(builder =>
        {
            builder.ToTable("document_versions");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.Number).HasColumnName("number");
            builder.Property(x => x.State).HasColumnName("state").IsRequired();
            builder.Property(x => x.ContentJson).HasColumnName("content").HasColumnType("jsonb").IsRequired();
            builder.Property(x => x.Markdown).HasColumnName("markdown").IsRequired();
            builder.Property(x => x.Reason).HasColumnName("reason").HasConversion<string>().IsRequired();
            builder.Property(x => x.Name).HasColumnName("name");
            builder.Property(x => x.Summary).HasColumnName("summary");
            builder.Property(x => x.EditorUserIds).HasColumnName("editor_user_ids").IsRequired();
            builder.Property(x => x.SuggestionId).HasColumnName("suggestion_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.HasIndex(x => new { x.DocumentId, x.Number }).IsUnique();
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentAppliedChange>(builder =>
        {
            builder.ToTable("document_applied_changes");
            builder.HasKey(x => new { x.DocumentId, x.ChangeId, x.Kind });
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.ChangeId).HasColumnName("change_id");
            builder.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>().IsRequired();
            builder.Property(x => x.Mode).HasColumnName("mode");
            builder.Property(x => x.AppliedAt).HasColumnName("applied_at");
            builder.Property(x => x.UserId).HasColumnName("user_id");
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentFile>(builder =>
        {
            builder.ToTable("document_files");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.Name).HasColumnName("name").IsRequired();
            builder.Property(x => x.ContentType).HasColumnName("content_type").IsRequired();
            builder.Property(x => x.SizeBytes).HasColumnName("size_bytes");
            builder.Property(x => x.StorageKey).HasColumnName("storage_key");
            builder.Property(x => x.Bytes).HasColumnName("bytes");
            builder.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.HasIndex(x => x.WorkspaceId);
            builder.HasIndex(x => x.DocumentId);
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        // CONTRACTS C16.2. user_id has no foreign key: users live in another context.
        modelBuilder.Entity<DocumentLink>(builder =>
        {
            builder.ToTable("document_links");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>().IsRequired();
            builder.Property(x => x.StoredToken).HasColumnName("token").HasMaxLength(DocumentLink.StoredTokenMaxLength).IsRequired();
            builder.Property(x => x.TokenHash).HasColumnName("token_hash").HasMaxLength(DocumentLink.TokenHashLength).IsRequired();
            builder.Property(x => x.Access).HasColumnName("access").HasConversion<string>().IsRequired();
            builder.Property(x => x.ShowCitations).HasColumnName("show_citations");
            builder.Property(x => x.ShowWaiting).HasColumnName("show_waiting");
            builder.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            builder.Property(x => x.ExpiryProcessedAt).HasColumnName("expiry_processed_at");
            builder.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            builder.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            builder.Property(x => x.SettingsVersion).HasColumnName("settings_version").HasDefaultValue(1);
            builder.Ignore(x => x.IsRevoked);
            builder.HasIndex(x => x.TokenHash).IsUnique();
            // One live link of each kind per document.
            builder.HasIndex(x => new { x.DocumentId, x.Kind }).IsUnique().HasFilter("revoked_at IS NULL");
            // The expiry sweep's scan.
            builder.HasIndex(x => x.ExpiresAt).HasFilter("revoked_at IS NULL AND expiry_processed_at IS NULL AND expires_at IS NOT NULL");
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentInvitation>(builder =>
        {
            builder.ToTable("document_invitations");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.Address).HasColumnName("address").HasMaxLength(DocumentInvitation.AddressMaxLength).IsRequired();
            builder.Property(x => x.Access).HasColumnName("access").HasConversion<string>().IsRequired();
            builder.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            builder.HasIndex(x => new { x.DocumentId, x.Address }).IsUnique();
            builder.HasIndex(x => x.ExpiresAt);
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentShare>(builder =>
        {
            builder.ToTable("document_shares");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.UserId).HasColumnName("user_id");
            builder.Property(x => x.Access).HasColumnName("access").HasConversion<string>().IsRequired();
            builder.Property(x => x.Source).HasColumnName("source").HasConversion<string>().IsRequired();
            builder.Property(x => x.LinkId).HasColumnName("link_id");
            builder.Property(x => x.GroupShareId).HasColumnName("group_share_id");
            builder.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            // One Direct and one Link share per person and document; one Group share per person and group share.
            builder.HasIndex(x => new { x.DocumentId, x.UserId, x.Source }).IsUnique().HasFilter("group_share_id IS NULL");
            builder.HasIndex(x => new { x.GroupShareId, x.UserId }).IsUnique().HasFilter("group_share_id IS NOT NULL");
            builder.HasIndex(x => x.UserId);
            builder.HasIndex(x => new { x.WorkspaceId, x.UserId });
            builder.HasIndex(x => x.LinkId);
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            builder.HasOne<DocumentLink>().WithMany().HasForeignKey(x => x.LinkId).OnDelete(DeleteBehavior.Cascade);
            builder.HasOne<DocumentGroupShare>().WithMany().HasForeignKey(x => x.GroupShareId).OnDelete(DeleteBehavior.Cascade);
        });

        // CONTRACTS C16.8: groups, their members, and the documents shared with them. Deleting a group deletes its
        // members and group shares, and each group share the Group shares held for it.
        modelBuilder.Entity<ShareGroup>(builder =>
        {
            builder.ToTable("share_groups");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.Name).HasColumnName("name").HasMaxLength(ShareGroup.MaxNameLength).IsRequired();
            builder.Property(x => x.NameKey).HasColumnName("name_key").HasMaxLength(ShareGroup.MaxNameLength).IsRequired();
            builder.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            builder.HasIndex(x => new { x.WorkspaceId, x.NameKey }).IsUnique();
        });

        modelBuilder.Entity<ShareGroupMember>(builder =>
        {
            builder.ToTable("share_group_members");
            builder.HasKey(x => new { x.GroupId, x.UserId });
            builder.Property(x => x.GroupId).HasColumnName("group_id");
            builder.Property(x => x.UserId).HasColumnName("user_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.AddedAt).HasColumnName("added_at");
            builder.HasIndex(x => x.UserId);
            builder.HasOne<ShareGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentGroupShare>(builder =>
        {
            builder.ToTable("document_group_shares");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.GroupId).HasColumnName("group_id");
            builder.Property(x => x.Access).HasColumnName("access").HasConversion<string>().IsRequired();
            builder.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            builder.HasIndex(x => new { x.DocumentId, x.GroupId }).IsUnique();
            builder.HasIndex(x => x.GroupId);
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            builder.HasOne<ShareGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        });

        // CONTRACTS C42.4: the embeds a host's stored projection lists. section_id and source_document_id have no
        // foreign key: a section is another context's, and either may be deleted while the host still shows its embed.
        modelBuilder.Entity<SectionEmbed>(builder =>
        {
            builder.ToTable("section_embeds");
            builder.HasKey(x => new { x.DocumentId, x.BlockId });
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.BlockId).HasColumnName("block_id").HasMaxLength(100);
            builder.Property(x => x.SectionId).HasColumnName("section_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.SourceDocumentId).HasColumnName("source_document_id");
            builder.Property(x => x.FirstSeenAt).HasColumnName("first_seen_at");
            builder.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
            builder.HasIndex(x => x.SectionId);
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        // CONTRACTS C42.8. section_id has no foreign key, as in section_embeds.
        modelBuilder.Entity<LiveValue>(builder =>
        {
            builder.ToTable("live_values");
            builder.HasKey(x => new { x.DocumentId, x.SectionId });
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.SectionId).HasColumnName("section_id");
            builder.HasIndex(x => x.SectionId);
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        // CONTRACTS C12.1: a person's starred and recently opened documents. user_id has no foreign key: users live in
        // another context. The (user, workspace, time) index serves each list.
        modelBuilder.Entity<DocumentStar>(builder =>
        {
            builder.ToTable("document_stars");
            builder.HasKey(x => new { x.UserId, x.DocumentId });
            builder.Property(x => x.UserId).HasColumnName("user_id");
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.StarredAt).HasColumnName("starred_at");
            builder.HasIndex(x => new { x.UserId, x.WorkspaceId, x.StarredAt });
            builder.HasIndex(x => x.DocumentId);
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentVisit>(builder =>
        {
            builder.ToTable("document_visits");
            builder.HasKey(x => new { x.UserId, x.DocumentId });
            builder.Property(x => x.UserId).HasColumnName("user_id");
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.VisitedAt).HasColumnName("visited_at");
            builder.HasIndex(x => new { x.UserId, x.WorkspaceId, x.VisitedAt });
            builder.HasIndex(x => x.DocumentId);
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        // CONTRACTS C12.2. User ids have no foreign key: users live in another context.
        modelBuilder.Entity<DocumentReview>(builder =>
        {
            builder.ToTable("document_reviews");
            builder.HasKey(x => x.DocumentId);
            builder.Property(x => x.DocumentId).HasColumnName("document_id").ValueGeneratedNever();
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            builder.Property(x => x.OwnerSince).HasColumnName("owner_since");
            builder.Property(x => x.IntervalDays).HasColumnName("interval_days");
            builder.Property(x => x.VerifiedAt).HasColumnName("verified_at");
            builder.Property(x => x.VerifiedByUserId).HasColumnName("verified_by_user_id");
            builder.Property(x => x.RemindedDueAt).HasColumnName("reminded_due_at");
            builder.Property(x => x.RemindedStage).HasColumnName("reminded_stage").HasConversion<string>();
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            builder.Ignore(x => x.IsReviewed);
            builder.ToTable(t => t.HasCheckConstraint("ck_document_reviews_interval",
                $"interval_days IS NULL OR interval_days BETWEEN {DocumentReview.MinIntervalDays} AND {DocumentReview.MaxIntervalDays}"));
            // The review sweep's scan and "documents I own".
            builder.HasIndex(x => new { x.OwnerUserId, x.WorkspaceId }).HasFilter("owner_user_id IS NOT NULL");
            builder.HasIndex(x => x.WorkspaceId);
            builder.HasOne<Document>().WithOne().HasForeignKey<DocumentReview>(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WeeklyReport>(builder =>
        {
            builder.ToTable("weekly_reports");
            builder.HasKey(x => x.DocumentId);
            builder.Property(x => x.DocumentId).HasColumnName("document_id").ValueGeneratedNever();
            builder.Property(x => x.Weekday).HasColumnName("weekday").HasConversion<string>();
            builder.Property(x => x.Time).HasColumnName("time");
            builder.Property(x => x.TimeZone).HasColumnName("time_zone");
            builder.Property(x => x.ReaderUserIds).HasColumnName("reader_user_ids");
            builder.Property(x => x.NextAt).HasColumnName("next_at");
            builder.Property(x => x.ToldVersionId).HasColumnName("told_version_id");
            builder.Ignore(x => x.Rhythm);
            builder.HasIndex(x => x.NextAt);
            builder.HasOne<Document>().WithOne().HasForeignKey<WeeklyReport>(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentVerification>(builder =>
        {
            builder.ToTable("document_verifications");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.UserId).HasColumnName("user_id");
            builder.Property(x => x.Note).HasColumnName("note").HasMaxLength(DocumentVerification.MaxNoteLength);
            builder.Property(x => x.VerifiedAt).HasColumnName("verified_at");
            builder.HasIndex(x => new { x.DocumentId, x.VerifiedAt });
            builder.HasIndex(x => x.WorkspaceId);
            builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        // project_id has no foreign key: projects live in another context. Erasing a workspace deletes its rows.
        modelBuilder.Entity<ProjectReviewSettings>(builder =>
        {
            builder.ToTable("project_review_settings");
            builder.HasKey(x => x.ProjectId);
            builder.Property(x => x.ProjectId).HasColumnName("project_id").ValueGeneratedNever();
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.IntervalDays).HasColumnName("interval_days");
            builder.Property(x => x.WeeklyChecks).HasColumnName("weekly_checks");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            builder.ToTable(t => t.HasCheckConstraint("ck_project_review_settings_interval",
                $"interval_days IS NULL OR interval_days BETWEEN {DocumentReview.MinIntervalDays} AND {DocumentReview.MaxIntervalDays}"));
            builder.HasIndex(x => x.WorkspaceId);
        });
    }
}
