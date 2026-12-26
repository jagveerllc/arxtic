using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Arxtic.Application.Common;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.Hooks;

public enum HookAnswerKind { Accepted, NotFound, TooManyRequests, Failed }

/// <summary>
/// What an anonymous hook route answers (CONTRACTS C34.5): 200, 404 or 429, each with an empty body, so nothing tells
/// a source, a project or a check's outcome apart. <see cref="HookAnswerKind.Failed"/> is the server's own failure.
/// </summary>
public sealed record HookAnswer(HookAnswerKind Kind, TimeSpan? RetryAfter = null)
{
    public static HookAnswer Accepted { get; } = new(HookAnswerKind.Accepted);
    public static HookAnswer NotFound { get; } = new(HookAnswerKind.NotFound);
    public static HookAnswer Failed { get; } = new(HookAnswerKind.Failed);
    public static HookAnswer TooMany(TimeSpan retryAfter) => new(HookAnswerKind.TooManyRequests, retryAfter);
}

/// <summary>
/// The limits counted after verification (C34.4 step 5): requests per minute per hook, or per app route. Only verified
/// requests are counted, so nobody else's requests use up a hook's permits.
/// </summary>
public interface IHookRateLimits
{
    /// <summary>
    /// Takes one of <paramref name="permitsPerMinute"/> permits for <paramref name="key"/> in the current minute; false,
    /// with when to try again, when none is left.
    /// </summary>
    bool TryAcquire(string key, int permitsPerMinute, out TimeSpan retryAfter);
}

/// <summary>
/// <see cref="IHookRateLimits"/> in this process: a fixed one-minute window per key, as the API's other limits are
/// (each API replica counts its own). Windows that have ended are dropped as keys pile up.
/// </summary>
public sealed class HookRateLimits(TimeProvider time) : IHookRateLimits
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private const int SweepAbove = 10_000;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Counter> _counters = new(StringComparer.Ordinal);

    private sealed class Counter
    {
        public DateTimeOffset Start;
        public int Count;
    }

    public bool TryAcquire(string key, int permitsPerMinute, out TimeSpan retryAfter)
    {
        var now = time.GetUtcNow();
        if (_counters.Count > SweepAbove)
            foreach (var (staleKey, stale) in _counters)
                if (now - stale.Start >= Window)
                    _counters.TryRemove(staleKey, out _);

        var counter = _counters.GetOrAdd(key, _ => new Counter { Start = now });
        lock (counter)
        {
            if (now - counter.Start >= Window)
            {
                counter.Start = now;
                counter.Count = 0;
            }
            if (counter.Count < permitsPerMinute)
            {
                counter.Count++;
                retryAfter = TimeSpan.Zero;
                return true;
            }
            retryAfter = counter.Start + Window - now;
            return false;
        }
    }
}

/// <summary>
/// Runs a per-source hook request through C34.4, steps 2 to 7. The per-IP limit and the body cap (step 1) come before,
/// in the route. Every refusal is the same <see cref="HookAnswer.NotFound"/>, and an unknown hook ID is still
/// verified, against <see cref="HookSecrets.DummySecret"/>, so it takes the same path as a wrong secret. Nothing here
/// throws for anything a sender controls; a hook never calls the model, only <see cref="ISourceCheckRequests"/>.
/// Logs hold the hook ID's first characters, the mode, the outcome and the time taken: never a secret, a signature,
/// a body or a path token.
/// </summary>
public sealed class SourceHookReceiver(
    ISourceHookStore hooks,
    AppSecret app,
    HookVerifiers verifiers,
    ISourceRepository sources,
    HookWorkspaceGate workspaces,
    ISourceCheckRequests checks,
    IHookRateLimits limits,
    IOptions<SourceHooksOptions> options,
    TimeProvider time,
    ILogger<SourceHookReceiver> logger)
{
    /// <summary>The longest delivery key stored as given; a longer one is stored as its SHA-256.</summary>
    private const int MaxDeliveryIdChars = 160;

    public async Task<HookAnswer> ReceiveAsync(string hookId, HookRequest request, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        SourceHook? hook = null;
        string outcome;
        HookAnswer answer;
        try
        {
            (answer, outcome) = await HandleAsync(hookId, request, found => hook = found, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError("Hook {HookId} failed: {Error}", HookSecrets.LogPrefix(hookId), ex.GetType().Name);
            (answer, outcome) = (HookAnswer.Failed, "failed");
        }
        logger.LogInformation("Hook {HookId} ({Mode}): {Outcome} in {Milliseconds} ms",
            HookSecrets.LogPrefix(hookId), hook?.Mode.ToString() ?? "-", outcome,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return answer;
    }

    private async Task<(HookAnswer, string)> HandleAsync(string hookId, HookRequest request, Action<SourceHook> found, CancellationToken ct)
    {
        // 2. The lookup. An unknown ID goes on with the dummy secret.
        var hook = HookSecrets.IsWellFormedHookId(hookId) ? await hooks.GetByHookIdAsync(hookId, ct) : null;
        var secret = hook is null ? null : app.Open(StoredSecrets.Hook, hook.SourceId, hook.SecretCiphertext);

        // 3. Verification, then everything else that refuses.
        var verdict = Verify(hook is not null && secret is not null ? hook.Mode : GuessMode(request), request,
            secret is null ? HookSecrets.DummySecret : Encoding.UTF8.GetBytes(secret));
        if (hook is null || secret is null || !verdict.Valid)
            return Refused("refused");
        found(hook);
        if (request.PathToken is not null && hook.Mode != HookMode.Token)
            return Refused("refused");
        if (!hook.Enabled || !options.Value.Enabled)
            return Refused("off");
        var source = await sources.GetByIdAsync(hook.SourceId, ct);
        if (source is null || !await workspaces.AllowsAsync(source, ct))
            return Refused("gone");

        var now = time.GetUtcNow().UtcDateTime;

        // 4. The per-hook limit, counted only for verified requests. It comes before the delivery is recorded: a
        // provider retries a 429 with the same delivery ID, and the retry must not look like a replay.
        if (!limits.TryAcquire($"hook:{hook.HookId}", options.Value.RequestsPerMinutePerHook, out var retryAfter))
            return (HookAnswer.TooMany(retryAfter), "limited");

        // 5. Replays end here, accepted.
        var recorded = verdict.DeliveryKey is { Length: > 0 } delivery ? DeliveryKey(hook.HookId, delivery) : null;
        if (recorded is not null && !await hooks.TryRecordDeliveryAsync(Provider(hook.Mode), recorded, now, ct))
        {
            await hooks.TouchAsync(source.Id, now, accepted: false, ct);
            return (HookAnswer.Accepted, "replayed");
        }
        try
        {
            return await RequestAsync(hook, source, request, now, ct);
        }
        catch when (recorded is not null)
        {
            // Our own failure answers 500: the delivery is forgotten again, so the provider's retry isn't a "replay".
            await hooks.ForgetDeliveryAsync(Provider(hook.Mode), recorded, CancellationToken.None);
            throw;
        }
    }

    /// <summary>Steps 6 and 7: the mode's event filter, then the check request.</summary>
    private async Task<(HookAnswer, string)> RequestAsync(SourceHook hook, Source source, HookRequest request, DateTime now, CancellationToken ct)
    {
        // 6. The mode's event filter: a ping, or a push to another branch, asks for nothing.
        if (verifiers.FilterFor(hook.Mode) is { } filter && !filter.Wants(source, request))
        {
            await hooks.TouchAsync(source.Id, now, accepted: false, ct);
            return (HookAnswer.Accepted, "filtered");
        }

        // 7. The request.
        var result = await checks.RequestAsync(source.Id, TriggerType.Webhook, null, ct);
        await hooks.TouchAsync(source.Id, now, accepted: true, ct);
        return (HookAnswer.Accepted, result.Outcome.ToString());
    }

    private static (HookAnswer, string) Refused(string why) => (HookAnswer.NotFound, why);

    private HookVerdict Verify(HookMode mode, HookRequest request, ReadOnlySpan<byte> secret)
    {
        var verifier = verifiers.For(mode) ?? verifiers.For(HookMode.Token)!;
        try
        {
            var verdict = verifier.Verify(request, secret);
            return verifiers.For(mode) is null ? HookVerdict.Invalid : verdict;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A verifier must not throw; if one does, the request is refused like any other.
            logger.LogWarning("The {Mode} hook verifier failed: {Error}", mode, ex.GetType().Name);
            return HookVerdict.Invalid;
        }
    }

    /// <summary>For an unknown hook: the mode whose proof the request carries, so it's verified the way a real one would be.</summary>
    private static HookMode GuessMode(HookRequest request) =>
        request.PathToken is not null ? HookMode.Token
        : request.Header(GitHubHookVerifier.SignatureHeader) is not null ? HookMode.GitHub
        : request.Header(JiraHookVerifier.SignatureHeader) is not null ? HookMode.Jira
        : request.Header(LinearHookVerifier.SignatureHeader) is not null ? HookMode.Linear
        : HookMode.Token;

    /// <summary><c>hook_deliveries.provider</c> for a per-source hook: its mode.</summary>
    internal static string Provider(HookMode mode) => mode.ToString().ToLowerInvariant();

    /// <summary>
    /// The delivery key for a per-source hook: its hook ID and the provider's ID, so two sources' hooks never share
    /// one; a provider ID too long to keep is stored as its SHA-256 (C34.1: at most 200 characters).
    /// </summary>
    internal static string DeliveryKey(string hookId, string delivery) =>
        $"{hookId}/{(delivery.Length <= MaxDeliveryIdChars ? delivery : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(delivery))))}";
}
