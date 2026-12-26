using Arxtic.Domain.Sources;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// The registry of per-source hook modes (CONTRACTS C34.3): one verifier per mode, and the event filters of the modes
/// that have one. Verifiers are stateless, so each mode adds one line here.
/// </summary>
public sealed class HookVerifiers
{
    private static readonly IHookVerifier[] Verifiers =
    [
        new TokenHookVerifier(),
        new GitHubHookVerifier(),
        new JiraHookVerifier(),
        new LinearHookVerifier(),
    ];

    private static readonly IHookEventFilter[] Filters =
    [
        new GitHubHookEventFilter(),
    ];

    private readonly Dictionary<HookMode, IHookVerifier> _verifiers = Verifiers.ToDictionary(v => v.Mode);
    private readonly Dictionary<HookMode, IHookEventFilter> _filters = Filters.ToDictionary(f => f.Mode);

    /// <summary>The modes this server can verify.</summary>
    public IReadOnlyCollection<HookMode> Modes => _verifiers.Keys;

    /// <summary>The mode's verifier, or null when this server has none for it.</summary>
    public IHookVerifier? For(HookMode mode) => _verifiers.GetValueOrDefault(mode);

    /// <summary>The mode's event filter, or null when every verified request asks for a check.</summary>
    public IHookEventFilter? FilterFor(HookMode mode) => _filters.GetValueOrDefault(mode);
}
