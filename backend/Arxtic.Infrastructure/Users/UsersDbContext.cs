using Arxtic.Domain.Users;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Downloads;
using Jagveer.Platform.Runtime.Push;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Users;

/// <summary>People, and what the app keeps to follow Accounts.</summary>
public class UsersDbContext : DbContext
{
    public UsersDbContext(DbContextOptions<UsersDbContext> options)
        : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();

    // Page and workspace metadata belong to other models in this same database. Apply their restrictions
    // through the feed's context so a lost cursor race rolls back ALL changes, including a stale release.
    private readonly Dictionary<Guid, DateTime?> _pages = [];
    private readonly Dictionary<string, DateTime?> _publishers = new(StringComparer.Ordinal);

    internal void SetPageVisibility(Guid document, DateTime? hiddenAt) => _pages[document] = hiddenAt;
    internal void SetPublisherVisibility(string workspace, DateTime? hiddenAt) => _publishers[workspace] = hiddenAt;

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (_pages.Count == 0 && _publishers.Count == 0)
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);

        var rows = Database.CurrentTransaction != null
            ? await SaveRestrictionsAsync(cancellationToken)
            : await Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
            {
                await using var transaction = await Database.BeginTransactionAsync(ct);
                var changed = await SaveRestrictionsAsync(ct);
                await transaction.CommitAsync(ct);
                return changed;
            }, cancellationToken);
        if (acceptAllChangesOnSuccess) ChangeTracker.AcceptAllChanges();
        _pages.Clear();
        _publishers.Clear();
        return rows;
    }

    private async Task<int> SaveRestrictionsAsync(CancellationToken cancellationToken)
    {
        var rows = await base.SaveChangesAsync(false, cancellationToken);
        foreach (var (id, hiddenAt) in _pages.OrderBy(p => p.Key))
            rows += await Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE documents SET page_hidden_at = {hiddenAt} WHERE id = {id}", cancellationToken);
        foreach (var (workspace, hiddenAt) in _publishers.OrderBy(p => p.Key, StringComparer.Ordinal))
            rows += await Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"Workspaces\" SET \"HiddenAtUtc\" = {hiddenAt} WHERE \"ExternalId\" = {workspace}", cancellationToken);
        return rows;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(builder =>
        {
            builder.ToTable("Users");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id)
                   .ValueGeneratedNever();
            builder.HasIndex(x => x.Sub).IsUnique();
            builder.Property(x => x.Sub).HasMaxLength(255).IsRequired();
            builder.Property(x => x.Name).HasMaxLength(200);
            builder.Property(x => x.Email).HasMaxLength(320);
            builder.Property(x => x.PictureUrl).HasMaxLength(2048);
            builder.Ignore(x => x.DisplayName);
        });

        modelBuilder.AddAccountTables();
        modelBuilder.AddDownloadTable();
        // Deleting an account deletes its devices, because they are here.
        modelBuilder.AddPushTables();
    }
}
