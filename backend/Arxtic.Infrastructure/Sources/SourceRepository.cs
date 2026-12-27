using Arxtic.Domain.Sources;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Arxtic.Infrastructure.Sources;

public class SourceRepository(SourcesDbContext dbContext) : ISourceRepository
{
    public async Task<Source?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await dbContext.Sources.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
    }

    public async Task<IReadOnlyList<Source>> ListByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
        ids.Count == 0 ? [] : await dbContext.Sources.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Source>> ListByProjectAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        return await dbContext.Sources
            .AsNoTracking()
            .Where(x => x.ProjectId == projectId)
            .OrderByDescending(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);
    }

    /// <summary>One query, whatever the number of projects.</summary>
    public async Task<IReadOnlyList<Source>> ListByProjectsAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken = default)
    {
        if (projectIds.Count == 0)
            return [];
        var ids = projectIds.ToArray();
        return await dbContext.Sources
            .AsNoTracking()
            .Where(x => ids.Contains(x.ProjectId))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Counted by the database, which knows a text's size without reading it.</summary>
    public async Task<long> TextBytesAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken = default)
    {
        if (projectIds.Count == 0)
            return 0;
        var ids = projectIds.ToArray();
        return await dbContext.Database.SqlQuery<long>($"""
            SELECT COALESCE(SUM(octet_length("ConnectionConfig")), 0)::bigint AS "Value"
            FROM "Sources"
            WHERE "ProjectId" = ANY({ids}) AND "ConnectorType" IN ({nameof(ConnectorType.StaticDoc)}, {nameof(ConnectorType.Manual)})
            """).SingleAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> ListDueForCheckAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        var dueBy = now.UtcDateTime;
        return await dbContext.Sources
            .AsNoTracking()
            .Where(x => x.NextCheckAt != null && x.NextCheckAt <= dueBy)
            .OrderBy(x => x.NextCheckAt)
            .Select(x => x.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task AddAsync(Source source, CancellationToken cancellationToken = default)
    {
        await dbContext.Sources.AddAsync(source, cancellationToken);
    }

    public Task DeleteAsync(Source source, CancellationToken cancellationToken = default)
    {
        dbContext.Sources.Remove(source);
        return Task.CompletedTask;
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkHookPendingAsync(Guid sourceId, DateTime atUtc, CancellationToken cancellationToken = default)
    {
        var at = DateTime.SpecifyKind(atUtc, DateTimeKind.Utc);
        await dbContext.Sources
            .Where(x => x.Id == sourceId && (x.HookPendingAt == null || x.HookPendingAt < at))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.HookPendingAt, at), cancellationToken);
    }

    public async Task<bool> ReloadAsync(Source source, CancellationToken cancellationToken = default)
    {
        var entry = dbContext.Entry(source);
        await entry.ReloadAsync(cancellationToken);
        return entry.State != EntityState.Detached;
    }
}
