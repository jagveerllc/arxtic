using Arxtic.Application.Documents.Collab;

namespace Arxtic.Application.Collaboration;

/// <summary>
/// A collab change that is safe to send again (a comment mark, a suggestion's registration): an answer of 503 means
/// "applied, not yet stored" (CONTRACTS C7), and a timeout or a dropped connection may mean the same. So it is sent
/// again, with the same IDs, after <see cref="Delays"/>; the last failure is thrown. A refusal
/// (<see cref="CollabRequestException"/>) and a collab service that isn't configured here are never retried.
/// </summary>
public static class CollabCalls
{
    public static IReadOnlyList<TimeSpan> Delays { get; set; } = [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1)];

    public static async Task<T> RetryAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call(cancellationToken);
            }
            catch (CollabUnavailableException ex) when (!ex.NotConfiguredHere && attempt < Delays.Count)
            {
                await Task.Delay(Delays[attempt], cancellationToken);
            }
        }
    }

    public static Task RetryAsync(Func<CancellationToken, Task> call, CancellationToken cancellationToken) =>
        RetryAsync<bool>(async ct =>
        {
            await call(ct);
            return true;
        }, cancellationToken);
}
