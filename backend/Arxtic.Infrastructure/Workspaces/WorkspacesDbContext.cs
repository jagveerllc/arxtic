using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Workspaces;

/// <summary>
/// Workspaces and their members (the app's copy of what Accounts says) and the activity log.
/// </summary>
public class WorkspacesDbContext : DbContext
{
    public WorkspacesDbContext(DbContextOptions<WorkspacesDbContext> options) : base(options) { }

    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<WorkspaceMember> WorkspaceMembers => Set<WorkspaceMember>();
    public DbSet<WorkspaceActivity> WorkspaceActivities => Set<WorkspaceActivity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Workspace>(builder =>
        {
            builder.ToTable("Workspaces");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).ValueGeneratedNever();
            builder.Property(x => x.ExternalId).HasMaxLength(WorkspaceClaims.MaxExternalIdLength).IsRequired();
            builder.Property(x => x.Slug).HasMaxLength(Workspace.MaxSlugLength).IsRequired();
            builder.Property(x => x.Name).HasMaxLength(WorkspaceClaims.MaxNameLength).IsRequired();
            builder.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.CreatedAtUtc).IsRequired();
            builder.Property(x => x.Revision).IsConcurrencyToken();
            builder.Ignore(x => x.IsPersonal);
            builder.Ignore(x => x.IsDeleted);

            builder.HasIndex(x => x.Slug).IsUnique();
            builder.HasIndex(x => x.ExternalId).IsUnique();
        });

        modelBuilder.Entity<WorkspaceMember>(builder =>
        {
            builder.ToTable("WorkspaceMembers");
            builder.HasKey(x => new { x.WorkspaceId, x.UserId });
            builder.Property(x => x.Role).HasConversion<string>().HasMaxLength(20).IsRequired();
            builder.Property(x => x.JoinedAtUtc).IsRequired();
            builder.HasIndex(x => x.UserId);
        });

        // The activity log (CONTRACTS C50). A new table, so it follows the snake_case naming of the tables added in 0.3.
        modelBuilder.Entity<WorkspaceActivity>(builder =>
        {
            builder.ToTable("workspace_activity");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
            builder.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            builder.Property(x => x.OccurredAt).HasColumnName("occurred_at");
            builder.Property(x => x.Action).HasColumnName("action").HasMaxLength(WorkspaceActivity.MaxActionLength).IsRequired();
            builder.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            builder.Property(x => x.PersonUserId).HasColumnName("person_user_id");
            builder.Property(x => x.TargetKind).HasColumnName("target_kind").HasMaxLength(WorkspaceActivity.MaxTargetKindLength);
            builder.Property(x => x.TargetId).HasColumnName("target_id");
            builder.Property(x => x.TargetLabel).HasColumnName("target_label").HasMaxLength(WorkspaceActivity.MaxTargetLabelLength);
            builder.Property(x => x.Subject).HasColumnName("subject").HasMaxLength(WorkspaceActivity.MaxSubjectLength);
            builder.Property(x => x.From).HasColumnName("from_value").HasMaxLength(WorkspaceActivity.MaxValueLength);
            builder.Property(x => x.To).HasColumnName("to_value").HasMaxLength(WorkspaceActivity.MaxValueLength);
            // The log pages one workspace newest first; the prune sweep deletes by age.
            builder.HasIndex(x => new { x.WorkspaceId, x.Id }).IsDescending(false, true);
            builder.HasIndex(x => x.OccurredAt);
        });
    }
}
