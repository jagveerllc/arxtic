using Arxtic.Domain.Pipeline;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Pipeline;

public sealed class ModelCallCounter(PipelineDbContext db) : IModelCallCounter
{
    public Task<int> CountAsync(Guid workspaceId, ModelCaller caller, DateOnly day, CancellationToken cancellationToken) =>
        db.ModelCallCounts.Where(x => x.WorkspaceId == workspaceId && x.Caller == caller && x.Day == day)
            .Select(x => x.Calls).SingleOrDefaultAsync(cancellationToken);

    public async Task<bool> TryAddAsync(Guid workspaceId, ModelCaller caller, DateOnly day, int? cap, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO model_call_counts (workspace_id, caller, day, calls) VALUES ({workspaceId}, {caller.ToString()}, {day}, 1)
            ON CONFLICT (workspace_id, caller, day) DO UPDATE SET calls = model_call_counts.calls + 1
            WHERE model_call_counts.calls < {cap ?? int.MaxValue}
            """, cancellationToken) == 1;
}
