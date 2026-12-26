using Arxtic.Domain.Retrieval;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Retrieval;

/// <summary>
/// Retrieval's chunks and snapshot embeddings (CONTRACTS C43.2): new tables, so names are snake_case. There is
/// no nearest-neighbour index: a search covers one snapshot's chunks. Rows reference sources, snapshots and workspaces in
/// other contexts by id only; <see cref="SourceChunkStore.PruneAsync"/> removes them when their snapshot is gone.
/// </summary>
public class RetrievalDbContext : DbContext
{
    public const int MaxModelLength = 200;

    public RetrievalDbContext(DbContextOptions<RetrievalDbContext> options) : base(options) { }

    public DbSet<SourceChunk> Chunks => Set<SourceChunk>();

    public DbSet<SnapshotEmbedding> Embeddings => Set<SnapshotEmbedding>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SourceChunk>(builder =>
        {
            builder.ToTable("source_chunks");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.SourceId).HasColumnName("source_id");
            builder.Property(x => x.SnapshotId).HasColumnName("snapshot_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.ChunkIndex).HasColumnName("chunk_index");
            builder.Property(x => x.StartOffset).HasColumnName("start_offset");
            builder.Property(x => x.Length).HasColumnName("length");
            builder.Property(x => x.Text).HasColumnName("text").IsRequired();
            builder.Property(x => x.TokenEstimate).HasColumnName("token_estimate");
            builder.Property(x => x.Model).HasColumnName("model").HasMaxLength(MaxModelLength).IsRequired();
            builder.Property(x => x.Dims).HasColumnName("dims");
            builder.Property(x => x.Embedding).HasColumnName("embedding").IsRequired();
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");

            builder.HasIndex(x => new { x.SnapshotId, x.ChunkIndex }).IsUnique();
            builder.HasIndex(x => x.SourceId);
        });

        modelBuilder.Entity<SnapshotEmbedding>(builder =>
        {
            builder.ToTable("snapshot_embeddings");
            builder.HasKey(x => x.SnapshotId);
            builder.Property(x => x.SnapshotId).HasColumnName("snapshot_id").ValueGeneratedNever();
            builder.Property(x => x.SourceId).HasColumnName("source_id");
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.Model).HasColumnName("model").HasMaxLength(MaxModelLength).IsRequired();
            builder.Property(x => x.Dims).HasColumnName("dims");
            builder.Property(x => x.Chunks).HasColumnName("chunks");
            builder.Property(x => x.Tokens).HasColumnName("tokens");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.Failures).HasColumnName("failures").HasDefaultValue(0);
            builder.Property(x => x.RetryAt).HasColumnName("retry_at");

            builder.HasIndex(x => x.SourceId);
        });
    }
}
