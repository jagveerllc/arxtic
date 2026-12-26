using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Notion;

public static class NotionServiceCollectionExtensions
{
    /// <summary>
    /// Notion (CONTRACTS C37): <c>Sources:Notion:*</c> (checked at startup), the connector, the check behind a pasted
    /// internal integration token, the request pace, and Notion's OAuth sign-in, which stays off until its client ID
    /// and secret are set. Nothing here is required.
    /// </summary>
    public static IServiceCollection AddNotionConnector(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<NotionOptions>().Bind(configuration.GetSection(NotionOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<NotionOptions>, NotionOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<INotionPacer, NotionPacer>();
        services.AddSingleton<NotionApi>();
        services.AddTokenCredentialChecker<NotionTokenCredentialChecker>();
        services.AddOAuthProvider<NotionOAuthProvider>();
        return services.AddConnector<NotionConnector>(ConnectorType.Notion);
    }
}
