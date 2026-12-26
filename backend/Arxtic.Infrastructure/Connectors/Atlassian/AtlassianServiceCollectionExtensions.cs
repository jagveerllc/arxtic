using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Confluence;
using Arxtic.Infrastructure.Connectors.Jira;
using Arxtic.Infrastructure.Connectors.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Infrastructure.Connectors.Atlassian;

public static class AtlassianServiceCollectionExtensions
{
    /// <summary>
    /// Jira and Confluence (CONTRACTS C39.1, C39.3): the connectors and the check behind a pasted token. They have no server
    /// settings: each project's credential names its site, which <c>Outbound:AllowedHosts</c> governs like any other address.
    /// </summary>
    public static IServiceCollection AddAtlassianConnectors(this IServiceCollection services)
    {
        services.AddScoped<AtlassianApi>();
        foreach (var product in new[] { AtlassianProduct.Jira, AtlassianProduct.Confluence })
            services.AddScoped<ITokenCredentialChecker>(provider => ActivatorUtilities.CreateInstance<AtlassianTokenCredentialChecker>(provider, product));
        return services
            .AddConnector<JiraConnector>(ConnectorType.Jira)
            .AddConnector<ConfluenceConnector>(ConnectorType.Confluence);
    }
}
