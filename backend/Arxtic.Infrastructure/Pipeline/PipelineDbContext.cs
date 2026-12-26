using Arxtic.Domain.Pipeline;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Pipeline;

public class PipelineDbContext : DbContext
{
    public PipelineDbContext(DbContextOptions<PipelineDbContext> options) : base(options) { }

    public DbSet<UpdateJob> UpdateJobs => Set<UpdateJob>();
    public DbSet<SectionRun> SectionRuns => Set<SectionRun>();
    public DbSet<SectionDeletionLedger> DeletionLedgers => Set<SectionDeletionLedger>();
    public DbSet<DocumentDeletionLedger> DocumentDeletionLedgers => Set<DocumentDeletionLedger>();
    public DbSet<ModelCallCount> ModelCallCounts => Set<ModelCallCount>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // --- UpdateJob ---
        modelBuilder.Entity<UpdateJob>(builder =>
        {
            builder.ToTable("UpdateJobs");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).ValueGeneratedNever();
            builder.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.TargetId).IsRequired();
            builder.Property(x => x.Trigger).HasConversion<string>().HasMaxLength(20).IsRequired().IsConcurrencyToken();
            builder.Property(x => x.ScheduledFor).IsRequired();
            builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.LockedBy).HasMaxLength(200);
            // A job may be Running again when the previous worker finishes late. Each new claim
            // changes one of these counters, even after a postponement refunds an attempt.
            builder.Property(x => x.AttemptCount).IsRequired().IsConcurrencyToken();
            builder.Property(x => x.MaxAttempts).IsRequired();
            builder.Property(x => x.CreatedAtUtc).IsRequired();
            builder.Property(x => x.ErrorMessage).HasMaxLength(2000);
            builder.Property(x => x.Phase).HasMaxLength(50);
            // A manual request can take over a queued run between a worker's read and its claim.
            builder.Property(x => x.RequestedByUserId).IsConcurrencyToken();
            builder.Property(x => x.Postponements).IsConcurrencyToken();
            // Written by the running worker alone (C11), so not a concurrency token: a beat never makes the worker's
            // own outcome look superseded.
            builder.Property(x => x.HeartbeatAtUtc);
            builder.Ignore(x => x.IsFinished);

            // Use a concurrency token on Status for optimistic concurrency
            builder.Property(x => x.Status).IsConcurrencyToken();

            builder.HasIndex(x => x.TargetId);
            builder.HasIndex(x => x.Status);
            // The latest job of a kind and target (sweep backoffs, pruning).
            builder.HasIndex(x => new { x.Kind, x.TargetId, x.CreatedAtUtc });
            // At most one queued or running job per kind and target (CONTRACTS C11): requests made at once
            // collapse into one job, and a retry or postponement never meets a second queued job.
            builder.HasIndex(x => new { x.Kind, x.TargetId })
                .IsUnique()
                .HasDatabaseName("IX_UpdateJobs_Kind_TargetId_Active")
                .HasFilter("\"Status\" IN ('Queued', 'Running')");
        });

        modelBuilder.Entity<ModelCallCount>(builder =>
        {
            builder.ToTable("model_call_counts");
            builder.HasKey(x => new { x.WorkspaceId, x.Caller, x.Day });
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.Caller).HasColumnName("caller").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.Day).HasColumnName("day");
            builder.Property(x => x.Calls).HasColumnName("calls");
        });

        // A new table, so it follows the snake_case naming of the tables added in 0.3 (CONTRACTS C4, C11).
        modelBuilder.Entity<SectionRun>(builder =>
        {
            builder.ToTable("section_runs");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.SectionId).HasColumnName("section_id");
            builder.Property(x => x.JobId).HasColumnName("job_id");
            builder.Property(x => x.Trigger).HasColumnName("trigger").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.InputsJson).HasColumnName("inputs").HasColumnType("jsonb");
            builder.Property(x => x.InputsHash).HasColumnName("inputs_hash").HasMaxLength(64);
            builder.Property(x => x.ModelName).HasColumnName("model_name").HasMaxLength(200);
            builder.Property(x => x.PromptTokens).HasColumnName("prompt_tokens");
            builder.Property(x => x.OutputTokens).HasColumnName("output_tokens");
            builder.Property(x => x.SuggestionId).HasColumnName("suggestion_id");
            builder.Property(x => x.Error).HasColumnName("error").HasMaxLength(SectionRun.MaxErrorLength);
            builder.Property(x => x.StartedAt).HasColumnName("started_at");
            builder.Property(x => x.CompletedAt).HasColumnName("completed_at");
            builder.HasIndex(x => new { x.SectionId, x.StartedAt });
            builder.HasIndex(x => x.JobId);
        });

        // What a section's direct changes removed since a person last reviewed it (CONTRACTS C25.3): one row per section.
        modelBuilder.Entity<SectionDeletionLedger>(builder =>
        {
            builder.ToTable("section_deletion_ledger");
            builder.HasKey(x => x.SectionId);
            builder.Property(x => x.SectionId).HasColumnName("section_id").ValueGeneratedNever();
            builder.Property(x => x.BaselineWords).HasColumnName("baseline_words");
            builder.Property(x => x.DeletedWords).HasColumnName("deleted_words");
            builder.Property(x => x.Since).HasColumnName("since");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });

        // The same for a document's top-level blocks outside live sections (agents' direct changes, C26.3).
        modelBuilder.Entity<DocumentDeletionLedger>(builder =>
        {
            builder.ToTable("document_deletion_ledger");
            builder.HasKey(x => x.DocumentId);
            builder.Property(x => x.DocumentId).HasColumnName("document_id").ValueGeneratedNever();
            builder.Property(x => x.BaselineWords).HasColumnName("baseline_words");
            builder.Property(x => x.DeletedWords).HasColumnName("deleted_words");
            builder.Property(x => x.Since).HasColumnName("since");
            builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });
    }
}
