using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Infrastructure.Connectors.Platform;

/// <summary>
/// Registration helpers for connectors (CONTRACTS C31.1). A connector's own <c>Add&lt;X&gt;Connector(configuration)</c>
/// extension calls <see cref="AddConnector{TConnector}"/> once, plus <c>AddOAuthProvider</c> or
/// <see cref="AddTokenCredentialChecker{TChecker}"/> when it signs in, and binds its own options.
/// </summary>
public static class ConnectorServiceCollectionExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TConnector"/> (scoped) as the connector for <paramref name="type"/>, resolved by
    /// <see cref="ConnectorFactory"/> as a keyed service. The concrete type is registered too.
    /// </summary>
    public static IServiceCollection AddConnector<TConnector>(this IServiceCollection services, ConnectorType type)
        where TConnector : class, ISourceConnector
    {
        services.AddScoped<TConnector>();
        services.AddKeyedScoped<ISourceConnector>(type, (provider, _) => provider.GetRequiredService<TConnector>());
        services.AddSingleton(new ConnectorRegistration(type));
        return services;
    }

    /// <summary>Registers the check behind a provider's pasted token (C33.3), found by its <see cref="ITokenCredentialChecker.Provider"/>.</summary>
    public static IServiceCollection AddTokenCredentialChecker<TChecker>(this IServiceCollection services)
        where TChecker : class, ITokenCredentialChecker =>
        services.AddScoped<ITokenCredentialChecker, TChecker>();

    public static IServiceCollection AddManualConnector(this IServiceCollection services, IConfiguration configuration) =>
        services.AddConnector<ManualConnector>(ConnectorType.Manual);

    public static IServiceCollection AddStaticDocConnector(this IServiceCollection services, IConfiguration configuration) =>
        services.AddConnector<StaticDocConnector>(ConnectorType.StaticDoc);

    public static IServiceCollection AddGitHubConnector(this IServiceCollection services, IConfiguration configuration) =>
        services.AddGitHub(configuration).AddConnector<GitHubConnector>(ConnectorType.GitHub);

    public static IServiceCollection AddApiConnector(this IServiceCollection services, IConfiguration configuration) =>
        services.AddConnector<ApiConnector>(ConnectorType.Api);

    public static IServiceCollection AddRssConnector(this IServiceCollection services, IConfiguration configuration) =>
        services.AddConnector<RssConnector>(ConnectorType.Rss);

    public static IServiceCollection AddWebPageConnector(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<WebPageExtractionGate>();
        return services.AddConnector<WebPageConnector>(ConnectorType.WebPage);
    }
}
