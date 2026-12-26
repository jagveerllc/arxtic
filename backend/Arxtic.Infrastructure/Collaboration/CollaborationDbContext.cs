using System.Text.Json;
using Arxtic.Domain.Collaboration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Arxtic.Infrastructure.Collaboration;

/// <summary>
/// Comments and mentions (CONTRACTS C19.4) and where the collaboration sweeps got to. Names are snake_case. Threads reference documents and users in other contexts by id only; a permanent document delete removes
/// a document's threads (their comments and mentions go through the foreign keys) and body mentions explicitly.
/// </summary>
public class CollaborationDbContext : DbContext
{
    public CollaborationDbContext(DbContextOptions<CollaborationDbContext> options) : base(options) { }

    public DbSet<CommentThread> Threads => Set<CommentThread>();
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<CommentMention> CommentMentions => Set<CommentMention>();
    public DbSet<CommentReaction> Reactions => Set<CommentReaction>();
    public DbSet<DocumentMention> DocumentMentions => Set<DocumentMention>();
    internal DbSet<SweepCursor> SweepCursors => Set<SweepCursor>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CommentThread>(builder =>
        {
            builder.ToTable("comment_threads");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.AnchorQuote).HasColumnName("anchor_quote").HasMaxLength(CommentThread.MaxQuoteLength);
            builder.Property(x => x.AnchorBlocks).HasColumnName("anchor_blocks").HasColumnType("jsonb").IsRequired()
                .HasDefaultValueSql("'[]'::jsonb")
                .HasConversion(
                    list => JsonSerializer.Serialize(list, JsonOptions),
                    json => JsonSerializer.Deserialize<List<string>>(json, JsonOptions) ?? new List<string>(),
                    new ValueComparer<IReadOnlyList<string>>(
                        (a, b) => a!.SequenceEqual(b!),
                        list => list.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)),
                        list => list.ToList()));
            builder.Property(x => x.AnchorState).HasColumnName("anchor_state").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.SuggestionId).HasColumnName("suggestion_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            builder.Property(x => x.LastActivityAt).HasColumnName("last_activity_at");
            builder.Property(x => x.ResolvedAt).HasColumnName("resolved_at");
            builder.Property(x => x.ResolvedByUserId).HasColumnName("resolved_by_user_id");
            builder.Property(x => x.AssignedToUserId).HasColumnName("assigned_to_user_id");
            builder.Property(x => x.AssignedByUserId).HasColumnName("assigned_by_user_id");
            builder.Property(x => x.AssignedAt).HasColumnName("assigned_at");
            builder.Ignore(x => x.IsAnchored);
            builder.Ignore(x => x.HasRepliesFromOthers);
            // A reply and a resolve (or two replies) at the same moment can't both win.
            builder.Property<uint>("Version").IsRowVersion();

            builder.HasMany(x => x.Comments).WithOne().HasForeignKey(c => c.ThreadId).OnDelete(DeleteBehavior.Cascade);
            builder.Navigation(x => x.Comments).UsePropertyAccessMode(PropertyAccessMode.Field).HasField("_comments");
            builder.HasIndex(x => new { x.DocumentId, x.Status, x.LastActivityAt }).IsDescending(false, false, true);
            // A person's open action items.
            builder.HasIndex(x => new { x.AssignedToUserId, x.Status }).HasFilter("assigned_to_user_id IS NOT NULL");
        });

        modelBuilder.Entity<Comment>(builder =>
        {
            builder.ToTable("comments");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.ThreadId).HasColumnName("thread_id");
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.AuthorUserId).HasColumnName("author_user_id");
            builder.Property(x => x.Body).HasColumnName("body").HasMaxLength(Comment.MaxBodyLength).IsRequired();
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.EditedAt).HasColumnName("edited_at");
            builder.Property(x => x.DeletedAt).HasColumnName("deleted_at");
            builder.Property(x => x.ViaAgent).HasColumnName("via_agent").HasMaxLength(Comment.MaxViaAgentLength);
            builder.Ignore(x => x.IsDeleted);

            builder.HasMany(x => x.Mentions).WithOne().HasForeignKey(m => m.CommentId).OnDelete(DeleteBehavior.Cascade);
            builder.Navigation(x => x.Mentions).UsePropertyAccessMode(PropertyAccessMode.Field).HasField("_mentions");
            builder.HasIndex(x => new { x.ThreadId, x.CreatedAt });
            builder.HasIndex(x => x.DocumentId);
        });

        modelBuilder.Entity<CommentMention>(builder =>
        {
            builder.ToTable("comment_mentions");
            builder.HasKey(x => new { x.CommentId, x.UserId });
            builder.Property(x => x.CommentId).HasColumnName("comment_id");
            builder.Property(x => x.UserId).HasColumnName("user_id");
        });

        modelBuilder.Entity<CommentReaction>(builder =>
        {
            builder.ToTable("comment_reactions");
            builder.HasKey(x => new { x.CommentId, x.UserId, x.Reaction });
            builder.Property(x => x.CommentId).HasColumnName("comment_id");
            builder.Property(x => x.UserId).HasColumnName("user_id");
            builder.Property(x => x.Reaction).HasColumnName("reaction").HasMaxLength(CommentReactions.MaxKeyLength);
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            // A deleted thread or comment takes its reactions with it.
            builder.HasOne<Comment>().WithMany().HasForeignKey(x => x.CommentId).OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(x => x.UserId);
        });

        modelBuilder.Entity<DocumentMention>(builder =>
        {
            builder.ToTable("document_mentions");
            builder.HasKey(x => new { x.DocumentId, x.UserId });
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.UserId).HasColumnName("user_id");
            builder.Property(x => x.FirstSeenAt).HasColumnName("first_seen_at");
            builder.Property(x => x.NotifiedAt).HasColumnName("notified_at");
        });

        modelBuilder.Entity<SweepCursor>(builder =>
        {
            builder.ToTable("sweep_cursors");
            builder.HasKey(x => x.Name);
            builder.Property(x => x.Name).HasColumnName("name").HasMaxLength(100);
            builder.Property(x => x.PositionAt).HasColumnName("position_at");
            builder.Property(x => x.PositionId).HasColumnName("position_id");
        });
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}

/// <summary>Where a sweep that reads another context's rows in order got to (<c>sweep_cursors</c>).</summary>
internal sealed class SweepCursor
{
    public string Name { get; set; } = string.Empty;
    public DateTime PositionAt { get; set; }
    public Guid PositionId { get; set; }
}
