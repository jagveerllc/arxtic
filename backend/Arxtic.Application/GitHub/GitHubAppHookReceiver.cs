using System.Diagnostics;
using System.Text;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.GitHub;

/// <summary>
/// <c>POST /api/hooks/github</c>, the GitHub App's own webhook (CONTRACTS C35.4). On only while the App is set up:
/// <c>X-Hub-Signature-256</c> with <c>GitHub:App:WebhookSecret</c> (anything else is a 404, as on every hook
/// route), an app-wide limit, then <c>X-GitHub-Delivery</c> recorded so a replay asks for nothing (C34.4 from step 4;
/// forgotten again when the delivery fails on this side, so its redelivery is read):
/// <list type="bullet">
/// <item>a push or a release asks for a check of each GitHub source that reads it (<see cref="GitHubEvent.Concerns"/>),
/// in every project whose GitHub account is this installation, where the workspace allows hooks;</item>
/// <item>after <c>installation</c> <c>deleted</c> or <c>suspend</c> those accounts have to be connected again (after
/// <c>unsuspend</c> they work again), once GitHub's API confirms the installation is gone or suspended (or active again): the body is signed, but
/// a captured delivery replays with another <c>X-GitHub-Delivery</c>, which isn't;</item>
/// <item>a ping and anything else are accepted and ask for nothing.</item>
/// </list>
/// It never calls the model, only <see cref="ISourceCheckRequests"/>.
/// </summary>
public sealed class GitHubAppHookReceiver(
    IOptions<GitHubOptions> options,
    ISourceHookStore hooks,
    IHookRateLimits limits,
    IProjectAccountRepository accounts,
    ISourceRepository sources,
    HookWorkspaceGate workspaces,
    ISourceCheckRequests checks,
    IGitHubAppTokens app,
    TimeProvider time,
    ILogger<GitHubAppHookReceiver> logger)
{
    /// <summary><c>hook_deliveries.provider</c> for the App's deliveries.</summary>
    public const string DeliveryProvider = "github-app";

    /// <summary>Verified deliveries per minute to the App's route, all installations together.</summary>
    public const int RequestsPerMinute = 600;

    public async Task<HookAnswer> ReceiveAsync(HookRequest request, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        string outcome;
        HookAnswer answer;
        try
        {
            (answer, outcome) = await HandleAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError("The GitHub App's hook failed: {Error}", ex.GetType().Name);
            (answer, outcome) = (HookAnswer.Failed, "failed");
        }
        logger.LogInformation("GitHub App hook ({Event}): {Outcome} in {Milliseconds} ms",
            request.Header(GitHubHookVerifier.EventHeader) ?? "-", outcome, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return answer;
    }

    private async Task<(HookAnswer, string)> HandleAsync(HookRequest request, CancellationToken ct)
    {
        var app = options.Value.App;
        if (!app.Configured)
            return (HookAnswer.NotFound, "off");
        var verdict = new GitHubHookVerifier().Verify(request, Encoding.UTF8.GetBytes(app.WebhookSecret));
        if (!verdict.Valid)
            return (HookAnswer.NotFound, "refused");

        // The limit comes before the delivery is recorded, so a delivery sent again after a 429 (with its delivery ID)
        // doesn't look like a replay.
        if (!limits.TryAcquire("github-app", RequestsPerMinute, out var retryAfter))
            return (HookAnswer.TooMany(retryAfter), "limited");

        var recorded = verdict.DeliveryKey is { Length: > 0 } delivery ? SourceHookReceiver.DeliveryKey("app", delivery) : null;
        if (recorded is not null && !await hooks.TryRecordDeliveryAsync(DeliveryProvider, recorded, time.GetUtcNow().UtcDateTime, ct))
            return (HookAnswer.Accepted, "replayed");
        try
        {
            return await HandleEventAsync(request, ct);
        }
        catch when (recorded is not null)
        {
            // Our own failure (GitHub's API confirming an installation, the database): it answers 500, so the delivery
            // is forgotten again, and GitHub's redelivery isn't taken for a replay.
            await hooks.ForgetDeliveryAsync(DeliveryProvider, recorded, CancellationToken.None);
            throw;
        }
    }

    private async Task<(HookAnswer, string)> HandleEventAsync(HookRequest request, CancellationToken ct)
    {
        var gitHubEvent = GitHubEvent.Parse(request.Header(GitHubHookVerifier.EventHeader), request.Body.Span);
        if (gitHubEvent?.InstallationId is not { } installationId)
            return (HookAnswer.Accepted, "ignored");

        return gitHubEvent.Kind switch
        {
            GitHubEventKind.Installation => (HookAnswer.Accepted, await InstallationChangedAsync(gitHubEvent, installationId, ct)),
            GitHubEventKind.Push or GitHubEventKind.Release => (HookAnswer.Accepted, await RequestChecksAsync(gitHubEvent, installationId, ct)),
            _ => (HookAnswer.Accepted, "ignored")
        };
    }

    /// <summary>
    /// The accounts of a removed or suspended installation have to be connected again; those of an unsuspended one work
    /// again. Only when GitHub's API agrees (<see cref="IGitHubAppTokens.InstallationStateAsync"/>): a replayed event whose
    /// installation is in another state changes nothing, and so does a failed call (it throws, and the delivery answers 500).
    /// </summary>
    private async Task<string> InstallationChangedAsync(GitHubEvent gitHubEvent, long installationId, CancellationToken ct)
    {
        if (gitHubEvent.Action is not ("deleted" or "suspend" or "unsuspend"))
            return "ignored";
        var held = await HoldingAsync(installationId, ct);
        if (held.Count == 0)
            return $"{gitHubEvent.Action}: 0 projects";

        var works = gitHubEvent.Action == "unsuspend";
        var actual = await app.InstallationStateAsync(installationId, ct);
        if (works != (actual == GitHubInstallationState.Active))
        {
            logger.LogWarning("GitHub App hook: an installation {Action} event GitHub's API doesn't confirm ({State}); nothing changed",
                gitHubEvent.Action, actual);
            return $"{gitHubEvent.Action}: not confirmed";
        }
        await accounts.SetRefusedAsync([.. held.Select(a => a.Id)], works ? null : time.GetUtcNow(), ct);
        return $"{gitHubEvent.Action}: {held.Count} projects";
    }

    /// <summary>A check request for each GitHub source the push or release concerns.</summary>
    private async Task<string> RequestChecksAsync(GitHubEvent gitHubEvent, long installationId, CancellationToken ct)
    {
        var requested = 0;
        foreach (var account in await HoldingAsync(installationId, ct))
        {
            if (account.RefusedAt is not null)
                continue;
            foreach (var source in await sources.ListByProjectAsync(account.OwnerId, ct))
            {
                if (GitHubSourceSettings.Parse(source) is not { } settings || !gitHubEvent.Concerns(settings)
                    || !await workspaces.AllowsAsync(source, ct))
                    continue;
                await checks.RequestAsync(source.Id, TriggerType.Webhook, null, ct);
                requested++;
            }
        }
        return $"{requested} check requests";
    }

    private Task<IReadOnlyList<OutsideAccount>> HoldingAsync(long installationId, CancellationToken ct) =>
        accounts.ListByAccountAsync(ConnectorType.GitHub, installationId.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
}
