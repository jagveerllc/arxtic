using Arxtic.Application.Assistant;
using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Workspaces;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Usage;

/// <summary>
/// How often a workspace may call the AI model in a day (UTC): <c>LiveSections:MaxModelCallsPerWorkspacePerDay</c> and
/// <c>Assistant:MaxModelCallsPerWorkspacePerDay</c>, 0 for no cap, and <see cref="SearchCap"/>. Every call counts, also
/// one that fails and so costs nothing, which keeps failures from being free work. A workspace of who runs the
/// installation has no cap (<see cref="WorkspaceEntitlements.UsageUnlimited"/>).
/// </summary>
public sealed class ModelCallCaps(
    IModelCallCounter counter, IOptions<LiveSectionsOptions> sections, IOptions<AssistantOptions> assistant, TimeProvider clock)
{
    /// <summary>
    /// Embedding the documents of a workspace, up to 64 passages a call: more than 10,000 pages a day.
    /// </summary>
    public const int SearchCap = 500;

    /// <summary>The server's cap, or null when there is none.</summary>
    public int? Cap(ModelCaller caller) => caller switch
    {
        ModelCaller.Assistant => assistant.Value.MaxModelCallsPerWorkspacePerDay,
        ModelCaller.LiveSections => sections.Value.MaxModelCallsPerWorkspacePerDay,
        _ => SearchCap
    } is > 0 and var cap ? cap : null;

    public async Task<bool> ReachedAsync(Workspace workspace, ModelCaller caller, CancellationToken cancellationToken) =>
        Cap(caller) is { } cap && !workspace.PlanAt(clock).UsageUnlimited
        && await counter.CountAsync(workspace.Id, caller, Today, cancellationToken) >= cap;

    /// <summary>402 <c>limit-reached</c> at the cap. It is the server's, so the problem doesn't link to an upgrade.</summary>
    public async Task RequireBelowAsync(Workspace workspace, ModelCaller caller, CancellationToken cancellationToken)
    {
        if (await ReachedAsync(workspace, caller, cancellationToken))
            throw LimitReached(caller);
    }

    /// <summary>Another worker may have used the last call since the initial check.</summary>
    public Task<bool> TryCountAsync(Workspace workspace, ModelCaller caller, CancellationToken cancellationToken) =>
        counter.TryAddAsync(workspace.Id, caller, Today, workspace.PlanAt(clock).UsageUnlimited ? null : Cap(caller), cancellationToken);

    public LimitReachedException LimitReached(ModelCaller caller) =>
        new(caller == ModelCaller.Assistant ? "assistant_model_calls_per_day" : "model_calls_per_day", Cap(caller)!.Value,
            $"{Sentence(caller)} Try again after midnight UTC.") { LinkKeys = [] };

    /// <summary>Why nothing was called at the cap.</summary>
    public string Sentence(ModelCaller caller) =>
        $"This workspace's {(caller == ModelCaller.Assistant ? "assistant has" : "live sections have")} called the AI model {Cap(caller)} times today, the most this server allows.";

    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
}
