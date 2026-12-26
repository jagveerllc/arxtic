using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents.Collab;

/// <summary>
/// Retries, in the background, a collab call that ends access (a revocation, the disconnect after a trash or restore)
/// when the collab service couldn't be reached: after 2, 4, 8, 15, 30 and 60 seconds (about two minutes in all), so a
/// short outage still closes the connections and refuses the old tokens well before they expire. Each attempt gets a
/// collab client of its own scope and <see cref="AttemptTimeout"/>. The last failure is logged as an error. A refusal
/// (<see cref="CollabRequestException"/>) isn't retried, and retries stop when the process does. One per process.
/// Retries merge by target: while one is pending for a document (or a workspace and user), a new failure for it
/// waits for that one, since it makes the same call. Document disconnects and membership revocations each have room
/// for <see cref="MaxPending"/> targets, so trashing and restoring documents can't crowd out revocations.
/// </summary>
public sealed class CollabRetries(IServiceScopeFactory scopes, TimeProvider time, ILogger<CollabRetries> logger) : IDisposable
{
    public static readonly IReadOnlyList<TimeSpan> DefaultDelays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];

    public const int DefaultMaxPending = 256;

    private readonly CancellationTokenSource _stopping = new();
    private readonly Dictionary<string, Task> _pending = new(StringComparer.Ordinal);

    /// <summary>The wait before each retry; <see cref="DefaultDelays"/> unless a test sets others.</summary>
    public IReadOnlyList<TimeSpan> Delays { get; init; } = DefaultDelays;

    /// <summary>How long one retry may take.</summary>
    public TimeSpan AttemptTimeout { get; init; } = CollabRevocations.DefaultTimeout;

    /// <summary>
    /// Most targets of one kind (documents, or members of workspaces) with a retry pending at once; past it, a failure
    /// is logged and not retried.
    /// </summary>
    public int MaxPending { get; init; } = DefaultMaxPending;

    /// <summary>The key of a document's retries.</summary>
    public static string DocumentKey(Guid documentId) => $"doc:{documentId}";

    /// <summary>The key of a user's retries in a workspace.</summary>
    public static string WorkspaceUserKey(Guid workspaceId, Guid userId) => $"ws:{workspaceId}:user:{userId}";

    /// <summary>A key's kind, its part before the first colon: each kind has its own <see cref="MaxPending"/>.</summary>
    private static string KindOf(string key) => key.IndexOf(':') is > 0 and var colon ? key[..colon] : key;

    /// <summary>Targets with a retry pending.</summary>
    public int Pending
    {
        get
        {
            lock (_pending)
                return _pending.Count;
        }
    }

    /// <summary>
    /// Whether a failed call is worth retrying: the collab service didn't answer, rather than refusing it or not being
    /// set up on this server.
    /// </summary>
    public static bool IsTransient(Exception ex) =>
        ex is not (CollabRequestException or CollabUnavailableException { NotConfiguredHere: true });

    /// <summary>
    /// Retries <paramref name="call"/> on <paramref name="key"/>'s target (<paramref name="what"/> names it in the log)
    /// in the background, unless a retry is already pending for it. Returns at once.
    /// </summary>
    public void Retry(string key, string what, Func<ICollabClient, CancellationToken, Task> call)
    {
        if (Delays.Count == 0)
            return;

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task task;
        lock (_pending)
        {
            if (_pending.ContainsKey(key))
            {
                logger.LogDebug("{What}: a retry for it is already pending", what);
                return;
            }
            var kind = KindOf(key);
            if (_pending.Keys.Count(k => KindOf(k) == kind) >= MaxPending)
            {
                logger.LogWarning("Not retrying {What}: {Max} collab retries of its kind are already pending", what, MaxPending);
                return;
            }
            task = Task.Run(async () =>
            {
                await start.Task;
                await RetryAsync(what, call, _stopping.Token);
            });
            _pending[key] = task;
        }

        task.ContinueWith(_ =>
        {
            lock (_pending)
            {
                if (_pending.TryGetValue(key, out var pending) && pending == task)
                    _pending.Remove(key);
            }
        }, TaskScheduler.Default);
        start.SetResult();
    }

    /// <summary>Completes when no retry is pending (for tests).</summary>
    public async Task IdleAsync()
    {
        while (true)
        {
            Task[] pending;
            lock (_pending)
                pending = [.. _pending.Values];
            if (pending.Length == 0)
                return;
            await Task.WhenAll(pending);
            await Task.Yield();
        }
    }

    private async Task RetryAsync(string what, Func<ICollabClient, CancellationToken, Task> call, CancellationToken stopping)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= Delays.Count; attempt++)
        {
            try
            {
                await Task.Delay(Delays[attempt - 1], time, stopping);
                await using var scope = scopes.CreateAsyncScope();
                var collab = scope.ServiceProvider.GetRequiredService<ICollabClient>();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                timeout.CancelAfter(AttemptTimeout);
                // WaitAsync bounds the wait even for a client that ignores its token.
                await call(collab, timeout.Token).WaitAsync(AttemptTimeout, time, stopping);
                logger.LogInformation("{What} succeeded on retry {Attempt}", what, attempt);
                return;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                if (!IsTransient(ex))
                    break;
            }
        }

        logger.LogError(
            "Gave up {What} after {Attempts} retries; tokens it would have refused expire within 15 minutes: {Reason}",
            what, Delays.Count, last is TimeoutException or OperationCanceledException ? "no answer" : last?.Message);
    }

    /// <summary>Stops the retries (the process is stopping). The token source stays, for retries still unwinding.</summary>
    public void Dispose() => _stopping.Cancel();
}
