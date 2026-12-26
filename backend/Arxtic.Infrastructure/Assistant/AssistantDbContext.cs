using System.Text.Json;
using Arxtic.Domain.Assistant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Arxtic.Infrastructure.Assistant;

/// <summary>
/// The assistant's runs (CONTRACTS C28.5, <c>assistant_runs</c>). A new table, so names are snake_case. Runs reference
/// workspaces, users, documents and suggestions in other contexts by id only, and are pruned after 30 days.
/// </summary>
public class AssistantDbContext : DbContext
{
    public AssistantDbContext(DbContextOptions<AssistantDbContext> options) : base(options) { }

    public DbSet<AssistantRun> Runs => Set<AssistantRun>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AssistantRun>(builder =>
        {
            builder.ToTable("assistant_runs");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.UserId).HasColumnName("user_id");
            builder.Property(x => x.DocumentId).HasColumnName("document_id");
            builder.Property(x => x.ProjectId).HasColumnName("project_id");
            builder.Property(x => x.Mode).HasColumnName("mode").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20);
            builder.Property(x => x.Prompt).HasColumnName("prompt").HasMaxLength(AssistantRun.MaxPromptLength).IsRequired();
            builder.Property(x => x.AnswerMarkdown).HasColumnName("answer_markdown").HasMaxLength(AssistantRun.MaxAnswerLength);
            Json(builder.Property(x => x.Citations).HasColumnName("citations"));
            builder.Property(x => x.Steps).HasColumnName("steps");
            builder.Property(x => x.ModelCalls).HasColumnName("model_calls");
            builder.Property(x => x.PromptTokens).HasColumnName("prompt_tokens");
            builder.Property(x => x.OutputTokens).HasColumnName("output_tokens");
            builder.Property(x => x.ModelName).HasColumnName("model_name").HasMaxLength(AssistantRun.MaxModelNameLength);
            builder.Property(x => x.SuggestionId).HasColumnName("suggestion_id");
            builder.Property(x => x.EditOutcome).HasColumnName("edit_outcome").HasColumnType("jsonb")
                .HasConversion(
                    value => value == null ? null : JsonSerializer.Serialize(value, JsonOptions),
                    json => json == null ? null : JsonSerializer.Deserialize<AssistantEditOutcome>(json, JsonOptions));
            builder.Property(x => x.CreatedDocumentId).HasColumnName("created_document_id");
            builder.Property(x => x.PreviousRunId).HasColumnName("previous_run_id");
            Json(builder.Property(x => x.StepLog).HasColumnName("step_log"));
            Json(builder.Property(x => x.Proposals).HasColumnName("proposals"));
            Json(builder.Property(x => x.AllowedLinks).HasColumnName("allowed_links"));
            builder.Property(x => x.Error).HasColumnName("error").HasMaxLength(AssistantRun.MaxErrorLength);
            builder.Property(x => x.CreatedAt).HasColumnName("created_at");
            builder.Property(x => x.CompletedAt).HasColumnName("completed_at");
            builder.Ignore(x => x.IsFinished);
            // A cancel and the run finishing at the same moment can't both win.
            builder.Property<uint>("Version").IsRowVersion();

            // The rate limit and one-at-a-time checks (per user, newest first), and pruning.
            builder.HasIndex(x => new { x.UserId, x.CreatedAt });
            builder.HasIndex(x => x.CreatedAt);
        });
    }

    /// <summary>A list stored as <c>jsonb</c> (never null: an empty list is <c>[]</c>).</summary>
    private static void Json<T>(PropertyBuilder<IReadOnlyList<T>> property) =>
        property.HasColumnType("jsonb").IsRequired().HasDefaultValueSql("'[]'::jsonb")
            .HasConversion(
                list => JsonSerializer.Serialize(list, JsonOptions),
                json => JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? new List<T>(),
                new ValueComparer<IReadOnlyList<T>>(
                    (a, b) => JsonSerializer.Serialize(a, JsonOptions) == JsonSerializer.Serialize(b, JsonOptions),
                    list => JsonSerializer.Serialize(list, JsonOptions).GetHashCode(),
                    list => list.ToList()));

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
