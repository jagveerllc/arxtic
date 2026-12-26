using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Application.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Sources.Hooks;

public static class SourceHooksServiceCollectionExtensions
{
    /// <summary>
    /// Check requests and source hooks (CONTRACTS C32, C34): <c>Sources:Hooks:*</c> (validated at startup), the
    /// verifiers, the hook store, the receiver, the per-hook limits and the delivery pruning sweep.
    /// </summary>
    public static IServiceCollection AddSourceHooks(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SourceHooksOptions>()
            .Bind(configuration.GetSection(SourceHooksOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<SourceHooksOptions>, SourceHooksOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);

        services.AddScoped<ISourceCheckRequests, SourceCheckRequests>();
        services.AddSingleton<HookVerifiers>();
        services.AddSingleton<IHookRateLimits, HookRateLimits>();
        services.AddScoped<ISourceHookStore, SourceHookStore>();
        services.AddScoped<SourceHookAccess>();
        services.AddScoped<HookWorkspaceGate>();
        services.AddScoped<SourceHookReceiver>();
        services.AddScoped<Arxtic.Application.GitHub.GitHubAppHookReceiver>();

        services.AddSingleton<HookDeliveryPruneClock>();
        services.AddScheduledSweep<HookDeliveryPruneSweep>();
        return services;
    }
}
