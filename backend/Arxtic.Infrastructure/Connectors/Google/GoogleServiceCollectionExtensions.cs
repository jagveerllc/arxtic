using Arxtic.Application.Google;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Google;

public static class GoogleServiceCollectionExtensions
{
    /// <summary>
    /// Google Drive and Docs (CONTRACTS C36): <c>Sources:Google:*</c> (checked at startup), the connector, Google's
    /// OAuth sign-in and the Google Docs import's export. Off until the OAuth client is set; nothing here is required.
    /// </summary>
    public static IServiceCollection AddGoogleDriveConnector(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<GoogleOptions>().Bind(configuration.GetSection(GoogleOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<GoogleOptions>, GoogleOptionsValidator>();
        services.AddScoped<GoogleApi>();
        services.AddScoped<GoogleDriveReader>();
        services.AddScoped<IGoogleDocExport, GoogleDocExport>();
        services.AddOAuthProvider<GoogleOAuthProvider>();
        return services.AddConnector<GoogleDriveConnector>(ConnectorType.GoogleDrive);
    }
}
