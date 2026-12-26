using System.Collections.Concurrent;

namespace Arxtic.Infrastructure.Connectors.Notion;

/// <summary>
/// Keeps Notion requests to <see cref="RequestsPerSecond"/> per credential (CONTRACTS C37.3: Notion's average rate
/// limit). Each request takes the next free slot, a third of a second after the one before; a 429 is still possible
/// (other processes, Notion's own bursts) and becomes a Busy check. Counted per process: several workers each keep
/// their own pace.
/// </summary>
public interface INotionPacer
{
    /// <summary>Waits until the next request for <paramref name="key"/> (a credential) may go.</summary>
    Task WaitAsync(string key, CancellationToken cancellationToken);
}

/// <summary><see cref="INotionPacer"/> in this process, with <see cref="TimeProvider"/>'s clock and delays.</summary>
public sealed class NotionPacer(TimeProvider time) : INotionPacer
{
    public const int RequestsPerSecond = 3;

    public static readonly TimeSpan Spacing = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / RequestsPerSecond + 1);

    private const int SweepAbove = 10_000;

    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    private sealed class Slot
    {
        public DateTimeOffset Next;
    }

    public Task WaitAsync(string key, CancellationToken cancellationToken)
    {
        var wait = Reserve(key);
        return wait <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(wait, time, cancellationToken);
    }

    /// <summary>Takes the next free slot for <paramref name="key"/>; answers how long until it.</summary>
    internal TimeSpan Reserve(string key)
    {
        var now = time.GetUtcNow();
        if (_slots.Count > SweepAbove)
            foreach (var (stale, slot) in _slots)
                if (slot.Next < now)
                    _slots.TryRemove(stale, out _);

        var reserved = _slots.GetOrAdd(key, _ => new Slot { Next = now });
        DateTimeOffset at;
        lock (reserved)
        {
            at = reserved.Next > now ? reserved.Next : now;
            reserved.Next = at + Spacing;
        }
        return at - now;
    }
}
