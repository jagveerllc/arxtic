using System.Text.Json;
using System.Text.Json.Serialization;
using Arxtic.Domain.Archives;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Arxtic.Infrastructure.Archives;

/// <summary>
/// Project and workspace archives (CONTRACTS C48): one row per export or import with its status, progress and report,
/// and with <c>Storage:Provider=database</c> the zip itself as numbered chunks. New tables, so names are snake_case.
/// Archives reference workspaces, projects and users in other contexts by id only.
/// </summary>
public class ArchivesDbContext : DbContext
{
    public ArchivesDbContext(DbContextOptions<ArchivesDbContext> options) : base(options) { }

    public DbSet<Archive> Archives => Set<Archive>();
    public DbSet<ArchiveChunk> Chunks => Set<ArchiveChunk>();

    internal static readonly JsonSerializerOptions ReportJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Archive>(builder =>
        {
            builder.ToTable("archives");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.ProjectId).HasColumnName("project_id");
            builder.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.Scope).HasColumnName("scope").HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.RequestedByUserId).HasColumnName("requested_by_user_id");
            builder.Property(x => x.FileName).HasColumnName("file_name").HasMaxLength(Archive.MaxFileNameLength).IsRequired();
            builder.Property(x => x.Storage).HasColumnName("storage").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.ChunkCount).HasColumnName("chunk_count");
            builder.Property(x => x.SizeBytes).HasColumnName("size_bytes");
            builder.Property(x => x.ItemsDone).HasColumnName("items_done");
            builder.Property(x => x.ItemsTotal).HasColumnName("items_total");
            builder.Property(x => x.Report).HasColumnName("report").HasColumnType("jsonb")
                .HasConversion(
                    report => JsonSerializer.Serialize(report, ReportJson),
                    json => JsonSerializer.Deserialize<ArchiveReport>(json, ReportJson),
                    new ValueComparer<ArchiveReport?>(
                        (a, b) => JsonSerializer.Serialize(a, ReportJson) == JsonSerializer.Serialize(b, ReportJson),
                        report => report == null ? 0 : report.Documents.GetHashCode(),
                        report => report));
            builder.Property(x => x.Error).HasColumnName("error").HasMaxLength(Archive.MaxErrorLength);
            builder.Property(x => x.JobId).HasColumnName("job_id");
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.StartedAt).HasColumnName("started_at");
            builder.Property(x => x.CompletedAt).HasColumnName("completed_at");
            builder.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            builder.Ignore(x => x.IsFinished);

            // A person's archives in a workspace, newest first; the workspace's active count; the expiry sweep.
            builder.HasIndex(x => new { x.WorkspaceId, x.RequestedByUserId, x.CreatedAt });
            builder.HasIndex(x => new { x.WorkspaceId, x.Status });
            builder.HasIndex(x => x.ExpiresAt);
        });

        modelBuilder.Entity<ArchiveChunk>(builder =>
        {
            builder.ToTable("archive_chunks");
            builder.HasKey(x => new { x.ArchiveId, x.Index });
            builder.Property(x => x.ArchiveId).HasColumnName("archive_id");
            builder.Property(x => x.Index).HasColumnName("index");
            builder.Property(x => x.Data).HasColumnName("data").IsRequired();
            builder.HasOne<Archive>().WithMany().HasForeignKey(x => x.ArchiveId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}

/// <summary>One stored part of an archive's zip (<c>Storage:Provider=database</c>).</summary>
public sealed class ArchiveChunk
{
    public Guid ArchiveId { get; set; }
    public int Index { get; set; }
    public byte[] Data { get; set; } = [];
}
