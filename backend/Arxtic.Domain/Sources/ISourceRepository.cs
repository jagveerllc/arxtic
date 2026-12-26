using System.Text;
using System;
using System.Collections.Generic;

namespace Arxtic.Domain.Sources;

public interface ISourceRepository
{
    Task<Source?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Source>> ListByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Source>> ListByProjectAsync(Guid projectId, CancellationToken cancellationToken = default);

    /// <summary>The sources of every project in <paramref name="projectIds"/>, in no particular order.</summary>
    async Task<IReadOnlyList<Source>> ListByProjectsAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken = default)
    {
        var sources = new List<Source>();
        foreach (var projectId in projectIds)
            sources.AddRange(await ListByProjectAsync(projectId, cancellationToken));
        return sources;
    }

    /// <summary>The bytes that uploaded documents take in these projects: a source keeps the text of its document.</summary>
    async Task<long> UploadedBytesAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken = default) =>
        (await ListByProjectsAsync(projectIds, cancellationToken))
            .Where(s => s.ConnectorType == ConnectorType.StaticDoc)
            .Sum(s => (long)Encoding.UTF8.GetByteCount(s.ConnectionConfig ?? string.Empty));

    /// <summary>Sources whose next check is due at <paramref name="now"/>, the most overdue first.</summary>
    Task<IReadOnlyList<Guid>> ListDueForCheckAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default);

    Task AddAsync(Source source, CancellationToken cancellationToken = default);
    Task DeleteAsync(Source source, CancellationToken cancellationToken = default);
    Task SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// A hook asked for a check of the source at <paramref name="atUtc"/> while one was running
    /// (<see cref="Source.NoteHookPending"/>). Written on its own, so a check holding the source can't overwrite it.
    /// </summary>
    async Task MarkHookPendingAsync(Guid sourceId, DateTime atUtc, CancellationToken cancellationToken = default)
    {
        if (await GetByIdAsync(sourceId, cancellationToken) is { } source)
        {
            source.NoteHookPending(atUtc);
            await SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Reads the source again, which someone may have edited, or a hook marked (CONTRACTS C32 rule 4), since it was loaded.
    /// False when it is gone. A check calls it before it records what it found.
    /// </summary>
    Task<bool> ReloadAsync(Source source, CancellationToken cancellationToken = default) => Task.FromResult(true);
}
