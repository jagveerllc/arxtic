using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Docx;
using Arxtic.Application.Documents.Duplication;
using Arxtic.Application.Documents.Embeds;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.PublicPages;
using Arxtic.Application.Documents.Reports;
using Arxtic.Application.Documents.Reviews;
using Arxtic.Application.Documents.Search;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Application.Documents.Sharing.Groups;
using Arxtic.Application.Documents.Versions;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Infrastructure.Collab;
using Jagveer.Platform.Runtime.Reports;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Documents;

public static class DocumentsServiceCollectionExtensions
{
    /// <summary>
    /// Documents: the repositories, search, the collab settings (<c>Collab:*</c>) and client, the collab token issuer,
    /// file storage (<c>Storage:*</c>; both validated at startup), and access and sharing (CONTRACTS C16): the
    /// resolver every document route asks, shares, links, their collab disconnects and the link expiry sweep;
    /// reviews and their reminder sweep (CONTRACTS C12.2); transclusion (CONTRACTS C42). The
    /// DbContext is registered with the others in <c>AddArxticDatabase</c>.
    /// </summary>
    public static IServiceCollection AddDocuments(this IServiceCollection services, IConfiguration configuration, SharingOptions sharing)
    {
        services.AddOptions<CollabOptions>()
            .Bind(configuration.GetSection(CollabOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<CollabOptions>, CollabOptionsValidator>();

        services.AddScoped<IDocumentRepository, DocumentRepository>();
        services.AddScoped<IDocumentVersionRepository, DocumentVersionRepository>();
        services.AddScoped<IDocumentFileRepository, DocumentFileRepository>();
        services.AddScoped<ISectionEmbedRepository, SectionEmbedRepository>();
        services.AddScoped<IPersonalDocumentRepository, PersonalDocumentRepository>();
        services.AddScoped<IDocumentSearch, DocumentSearch>();
        services.AddScoped<DocumentFinder>();
        services.AddScoped<DocumentReader>();
        services.AddScoped<IPassageStore, PassageStore>();
        services.AddScoped<RelatedDocuments>(); // Also needs retrieval's services.
        services.AddScheduledSweep<DocumentEmbeddingSweep>();
        services.AddScoped<DocumentViewBuilder>();
        services.AddScoped<VersionViewBuilder>();
        services.AddScoped<DocumentCreator>();
        services.AddScoped<DocumentDuplicator>(); // Also needs the live sections' and collaboration's repositories.

        // Reviews (CONTRACTS C12.2, C12.3): owners, intervals, verifications, the sweep that reminds owners, and weekly checks.
        services.AddScoped<IDocumentReviewRepository, DocumentReviewRepository>();
        services.AddScoped<DocumentReviewViews>();
        services.AddScheduledSweep<ReviewReminderSweep>();
        // Weekly reports (C12.4).
        services.AddScoped<IWeeklyReportRepository, WeeklyReportRepository>();
        services.AddScoped<ReportReaders>();
        services.AddScheduledSweep<WeeklyReportSweep>();
        services.AddScheduledSweep<WeeklyCheckSweep>();
        services.AddScoped<IJobHandler, CheckDocumentJobHandler>();

        // Access and sharing.
        services.AddSingleton(Options.Create(sharing));
        services.AddScoped<IDocumentSharingRepository, DocumentSharingRepository>();
        services.AddScoped<IShareGroupRepository, ShareGroupRepository>();
        services.AddScoped<GroupSharing>();
        services.AddScoped<DocumentShareGrants>();
        services.AddScoped<IDocumentAccessResolver, DocumentAccessResolver>();
        services.AddScoped<SharingGuests>();
        services.AddScoped<SharedDocumentOpener>();
        services.AddScoped<SharingViewBuilder>();
        services.AddScoped<DocumentRestriction>();
        services.AddScoped<ShareRevocations>();
        services.AddScheduledSweep<LinkExpirySweep>();

        // Links that work without signing in: signed file URLs (Files:*) and public pages (Public:*).
        services.AddOptions<FilesOptions>().Bind(configuration.GetSection(FilesOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<FilesOptions>, FilesOptionsValidator>();
        services.AddSingleton<SignedFileUrls>();
        services.AddOptions<PublicPagesOptions>().Bind(configuration.GetSection(PublicPagesOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<PublicPagesOptions>, PublicPagesOptionsValidator>();
        services.AddSingleton<PublicRenderCache>();
        services.AddScoped<PublicPageReader>();
        services.AddReports<ReportablePages>();

        // Transclusion (CONTRACTS C42; Embeds:*): the resolver every embed answer goes through (the embed routes,
        // exports, public pages), its render cache, and the sweep behind the picker's counts.
        services.AddOptions<EmbedsOptions>().Bind(configuration.GetSection(EmbedsOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<EmbedsOptions>, EmbedsOptionsValidator>();
        services.AddSingleton<EmbedRenderCache>();
        services.AddScoped<SectionEmbedResolver>();
        services.AddScoped<LiveValues>();
        services.AddScheduledSweep<EmbedSweep>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ICollabTokenIssuer, CollabTokenIssuer>();
        services.AddScoped<CollabRevocations>();
        services.AddSingleton<CollabRetries>();
        services.AddHttpClient<ICollabClient, HttpCollabClient>(HttpCollabClient.Configure)
            .ConfigurePrimaryHttpMessageHandler(HttpCollabClient.CreateHandler);

        services.AddStorage(configuration);
        services.AddScoped<FileStore>();
        services.AddScoped<FileDownloads>();
        services.AddScoped<DocumentFileCopies>();
        services.AddScoped<Arxtic.Application.Documents.DocumentPurge>();
        services.AddScheduledSweep<Arxtic.Application.Documents.DocumentPurgeSweep>();
        services.AddScoped<WorkspaceStorage>();

        // DOCX import and export (CONTRACTS C24): the import cap (Documents:MaxDocxImportBytes) and the export's images.
        services.AddOptions<DocumentsOptions>().Bind(configuration.GetSection(DocumentsOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<DocumentsOptions>, DocumentsOptionsValidator>();
        services.AddScoped<DocxExportImages>();

        return services;
    }
}
