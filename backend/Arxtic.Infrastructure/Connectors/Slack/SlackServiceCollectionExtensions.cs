using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Slack;

public static class SlackServiceCollectionExtensions
{
    /// <summary>
    /// Slack (CONTRACTS C38): <c>Sources:Slack:*</c> (checked at startup), the connector and its name cache, the check
    /// behind a pasted bot token, "Add to Slack" (off until its client ID and secret are set) and the app's Events hook
    /// (off until its signing secret is set). Nothing here is required.
    /// </summary>
    public static IServiceCollection AddSlackConnector(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SlackOptions>().Bind(configuration.GetSection(SlackOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<SlackOptions>, SlackOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SlackDirectory>();
        services.AddSingleton<SlackApi>();
        services.AddScoped<SlackAppHookReceiver>();
        services.AddTokenCredentialChecker<SlackTokenCredentialChecker>();
        services.AddOAuthProvider<SlackOAuthProvider>();
        return services.AddConnector<SlackConnector>(ConnectorType.Slack);
    }
}
