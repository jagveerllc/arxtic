using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Connectors.Atlassian;
using Arxtic.Infrastructure.Connectors.Google;
using Arxtic.Infrastructure.Connectors.InboundEmail;
using Arxtic.Infrastructure.Connectors.Linear;
using Arxtic.Infrastructure.Connectors.Notion;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Infrastructure.Connectors.Slack;
using Arxtic.Infrastructure.Sources.Hooks;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Sources;

public static class SourcesServiceCollectionExtensions
{
    /// <summary>
    /// The Sources area: <c>Sources:*</c> settings (validated at startup), repositories, connectors, the source
    /// checker and the snapshot pruner. Needs the database, workspaces and entitlements to be registered too.
    /// </summary>
    public static IServiceCollection AddSources(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SourcesOptions>()
            .Bind(configuration.GetSection(SourcesOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<SourcesOptions>, SourcesOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);

        services.AddScoped<ISourceRepository, SourceRepository>();
        services.AddScoped<ISourceSnapshotRepository, SourceSnapshotRepository>();
        services.AddScoped<ISourceChecker, SourceChecker>();
        services.AddScoped<ISourceSnapshotPruner, SourceSnapshotPruner>();

        // The accounts projects read other services through (CONTRACTS C33).
        services.AddOutsideAccounts<SourcesDbContext>();
        services.AddScoped<IProjectAccountRepository, ProjectAccountRepository>();
        services.AddScoped<ProjectAccounts>();
        services.AddScoped<PublicSourceLinks>();
        services.AddScoped<ICredentialAccess, CredentialAccess>();

        services.AddHttpClient();
        services.AddSingleton<PdfTextExtractor>();
        services.AddScoped<IDocumentParser, DocumentParser>();
        services.AddScoped<IConnectorFactory, ConnectorFactory>();

        // Connectors: one line each (CONTRACTS C31.1).
        services.AddManualConnector(configuration);
        services.AddStaticDocConnector(configuration);
        services.AddGitHubConnector(configuration);
        services.AddApiConnector(configuration);
        services.AddRssConnector(configuration);
        services.AddWebPageConnector(configuration);
        services.AddGoogleDriveConnector(configuration);
        services.AddNotionConnector(configuration);
        services.AddSlackConnector(configuration);
        services.AddAtlassianConnectors();
        services.AddLinearConnector(configuration);
        services.AddInboundEmailConnector(configuration);

        // Check requests and source hooks (CONTRACTS C32, C34).
        services.AddSourceHooks(configuration);

        return services;
    }
}
