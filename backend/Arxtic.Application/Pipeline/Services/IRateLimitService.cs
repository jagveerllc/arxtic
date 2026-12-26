using System;
using System.Threading;
using System.Threading.Tasks;

namespace Arxtic.Application.Pipeline.Services;

/// <summary>
/// Rate-limiting service that controls AI generation throughput per user.
/// </summary>
public interface IRateLimitService
{
    /// <summary>
    /// Check whether a generation is within the daily quota: per requesting user and target (a live section) when
    /// <paramref name="userId"/> is set; scheduled and anonymous runs (null user) are capped per target alone.
    /// </summary>
    Task<bool> CanGenerateAsync(Guid? userId, Guid targetId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts one generation for the current day: called once a run has reserved usage, before any model call, so
    /// failed calls and retries count too.
    /// </summary>
    Task IncrementAsync(Guid? userId, Guid targetId, CancellationToken cancellationToken = default);
}
