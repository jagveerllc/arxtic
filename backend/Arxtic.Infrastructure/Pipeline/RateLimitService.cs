using Arxtic.Application.Pipeline.Services;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Pipeline;

/// <summary>
/// In-memory rate limit of AI generations: per requesting user and target (a live section) per UTC day, or per
/// target alone for scheduled runs with no requester. Every attempt counts once it has reserved usage, failed calls
/// and retries included. Counts are held in the process, so each worker counts its own (a known limit,
/// docs/configuration.md); the workspace's daily cap (<c>WorkspaceModelCalls</c>) holds across them. Only today's
/// counts are kept: the first call of a new UTC day drops the previous day's.
/// </summary>
public sealed class RateLimitService(ILogger<RateLimitService> logger, TimeProvider? time = null) : IRateLimitService
{
    private const int DailyLimit = 50;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<(Guid? User, Guid Target), int> _counters = [];
    private DateOnly _day;

    public Task<bool> CanGenerateAsync(Guid? userId, Guid targetId, CancellationToken cancellationToken = default)
    {
        var count = Count(userId, targetId);
        var canGenerate = count < DailyLimit;

        if (!canGenerate)
        {
            logger.LogWarning(
                "Rate limit reached for target {TargetId}: {Count}/{Limit} generations today",
                targetId, count, DailyLimit);
        }

        return Task.FromResult(canGenerate);
    }

    public Task IncrementAsync(Guid? userId, Guid targetId, CancellationToken cancellationToken = default)
    {
        int newCount;
        lock (_lock)
        {
            var key = Today(userId, targetId);
            newCount = _counters.GetValueOrDefault(key) + 1;
            _counters[key] = newCount;
        }

        logger.LogDebug("Incremented generation count for target {TargetId}: {Count}/{Limit}", targetId, newCount, DailyLimit);
        return Task.CompletedTask;
    }

    /// <summary>Today's count for the user and target.</summary>
    internal int Count(Guid? userId, Guid targetId)
    {
        lock (_lock)
            return _counters.GetValueOrDefault(Today(userId, targetId));
    }

    /// <summary>How many user and target pairs have a count today.</summary>
    internal int Tracked
    {
        get
        {
            lock (_lock)
                return _counters.Count;
        }
    }

    /// <summary>The key for today, after dropping an earlier day's counts. Call under <see cref="_lock"/>.</summary>
    private (Guid? User, Guid Target) Today(Guid? userId, Guid targetId)
    {
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        if (today != _day)
        {
            _counters.Clear();
            _day = today;
        }
        return (userId is { } id && id != Guid.Empty ? id : null, targetId);
    }
}
