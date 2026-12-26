using Arxtic.Application.Common;
using Arxtic.Domain.Assistant;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Assistant;

public sealed class AssistantRunRepository(AssistantDbContext db) : IAssistantRunRepository
{
    public Task<AssistantRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        db.Runs.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    public Task<AssistantRun?> ReadAsync(Guid id, CancellationToken cancellationToken = default) =>
        db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    public async Task AddAsync(AssistantRun run, CancellationToken cancellationToken = default) =>
        await db.Runs.AddAsync(run, cancellationToken);

    public Task<int> CountStartedSinceAsync(Guid userId, DateTime since, CancellationToken cancellationToken = default)
    {
        var from = DateTime.SpecifyKind(since, DateTimeKind.Utc);
        return db.Runs.CountAsync(r => r.UserId == userId && r.CreatedAt >= from, cancellationToken);
    }

    public Task<AssistantRun?> FindRunningAsync(Guid userId, DateTime since, CancellationToken cancellationToken = default)
    {
        var from = DateTime.SpecifyKind(since, DateTimeKind.Utc);
        return db.Runs.AsNoTracking()
            .Where(r => r.UserId == userId && r.CreatedAt >= from && r.Status == AssistantRunStatus.Running)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AssistantRun>> ListRecentAsync(
        Guid userId, Guid workspaceId, AssistantMode mode, int limit, CancellationToken cancellationToken = default) =>
        await db.Runs.AsNoTracking()
            .Where(r => r.UserId == userId && r.WorkspaceId == workspaceId && r.Mode == mode)
            .OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public Task<int> FailStaleAsync(DateTime startedBefore, string message, DateTime now, CancellationToken cancellationToken = default)
    {
        var before = DateTime.SpecifyKind(startedBefore, DateTimeKind.Utc);
        var at = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        return db.Runs.Where(r => r.Status == AssistantRunStatus.Running && r.CreatedAt < before)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.Status, AssistantRunStatus.Failed)
                .SetProperty(r => r.Error, message)
                .SetProperty(r => r.CompletedAt, at), cancellationToken);
    }

    public Task<int> PruneAsync(DateTime createdBefore, CancellationToken cancellationToken = default)
    {
        var before = DateTime.SpecifyKind(createdBefore, DateTimeKind.Utc);
        return db.Runs.Where(r => r.CreatedAt < before).ExecuteDeleteAsync(cancellationToken);
    }

    /// <exception cref="ConflictException">The run changed meanwhile (a cancel, or the run finishing); it is reloaded.</exception>
    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            foreach (var entry in ex.Entries)
                await entry.ReloadAsync(CancellationToken.None);
            throw new ConflictException("The assistant request changed meanwhile.");
        }
    }
}
