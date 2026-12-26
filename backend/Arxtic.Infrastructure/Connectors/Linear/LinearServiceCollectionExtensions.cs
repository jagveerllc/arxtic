using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Linear;

public static class LinearServiceCollectionExtensions
{
    /// <summary>
    /// Linear (CONTRACTS C39.2): <c>Sources:Linear:*</c> (checked at startup), the connector, the check behind a pasted
    /// API key, and Linear's OAuth sign-in, which stays off until its client ID and secret are set. Nothing here is
    /// required.
    /// </summary>
    public static IServiceCollection AddLinearConnector(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<LinearOptions>().Bind(configuration.GetSection(LinearOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<LinearOptions>, LinearOptionsValidator>();
        services.AddSingleton<LinearApi>();
        services.AddTokenCredentialChecker<LinearTokenCredentialChecker>();
        services.AddOAuthProvider<LinearOAuthProvider>();
        return services.AddConnector<LinearConnector>(ConnectorType.Linear);
    }
}
