using Arxtic.Application.Archives;
using Arxtic.Application.Worker;
using Arxtic.Domain.Archives;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Archives;

public static class ArchivesServiceCollectionExtensions
{
    /// <summary>
    /// Project and workspace archives (CONTRACTS C48): the settings (<c>Archives:*</c>, validated at startup), the
    /// repository and the zip store, the exporter and importer, signed download links, both job kinds and the expiry
    /// sweep, and in a worker the archive lane's own job loop. The DbContext is registered with the others in
    /// <c>AddArxticDatabase</c>. Needs documents, sources and live sections registered too.
    /// </summary>
    public static IServiceCollection AddArchives(this IServiceCollection services, IConfiguration configuration, bool runsWorker)
    {
        services.AddOptions<ArchivesOptions>().Bind(configuration.GetSection(ArchivesOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ArchivesOptions>, ArchivesOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);

        services.AddScoped<IArchiveRepository, ArchiveRepository>();
        services.AddScoped<ArchiveStore>();
        services.AddScoped<ArchiveRequests>();
        services.AddScoped<ArchiveExporter>();
        services.AddScoped<ArchiveSections>();
        services.AddScoped<ArchiveSources>();
        services.AddScoped<ArchiveImporter>();
        services.AddSingleton<SignedArchiveUrls>();
        services.AddScoped<IJobHandler, ExportArchiveJobHandler>();
        services.AddScoped<IJobHandler, ImportArchiveJobHandler>();
        services.AddScheduledSweep<ArchiveExpirySweep>();
        if (runsWorker)
            services.AddHostedService<ArchiveJobProcessorService>();
        return services;
    }
}
