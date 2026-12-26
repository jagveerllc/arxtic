using Arxtic.Application.Ai.Sections;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Sources;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.LiveSections.Templates;
using Arxtic.Application.Pipeline.Runs;
using Arxtic.Application.Pipeline;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Pipeline.Sweeps;
using Arxtic.Application.Usage;
using Arxtic.Application.Worker;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Infrastructure.Pipeline;
using Jagveer.Platform.Runtime.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.LiveSections;

public static class LiveSectionsServiceCollectionExtensions
{
    /// <summary>
    /// Live sections and the pipeline: <c>LiveSections:*</c> settings (validated at startup, and passed to the patch
    /// validator), the repositories, jobs (the usage gate, the caps on model calls, the rate limit), section runs, suggestions and
    /// notifications, the job handlers and the scheduled sweeps (source checks, section rhythms, placement, snapshot
    /// pruning, orphaned suggestions), and project channels. The DbContexts are registered
    /// with the others in <c>AddArxticDatabase</c>. Needs documents, sources, AI, workspaces and usage registered too.
    /// </summary>
    public static IServiceCollection AddLiveSections(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<LiveSectionsOptions>()
            .Bind(configuration.GetSection(LiveSectionsOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<LiveSectionsOptions>, LiveSectionsOptionsValidator>();
        services.AddOptions<PatchValidatorOptions>().Configure<IOptions<LiveSectionsOptions>>((validator, live) =>
        {
            validator.MaxEdits = live.Value.MaxEditsPerRun;
            validator.LargeDeletionThreshold = live.Value.AutoDeleteThreshold;
        });
        services.TryAddSingleton(TimeProvider.System);

        // Jobs and the services AI generations share.
        services.AddScoped<IUpdateJobRepository, UpdateJobRepository>();
        services.AddScoped<ISectionRunRepository, SectionRunRepository>();
        services.AddScoped<ISectionDeletionLedgerRepository, SectionDeletionLedgerRepository>();
        services.AddScoped<IDocumentDeletionLedgerRepository, DocumentDeletionLedgerRepository>();
        services.AddScoped<AiGenerationGate>();
        services.AddScoped<IModelCallCounter, ModelCallCounter>();
        services.AddScoped<ModelCallCaps>();
        services.AddSingleton<IRateLimitService, RateLimitService>();

        services.AddScoped<ILiveSectionRepository, LiveSectionRepository>();
        services.AddScoped<ISuggestionRepository, SuggestionRepository>();
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<SectionInputs>();
        services.AddScoped<CycleDetectionService>();
        services.AddScoped<LiveSectionViewBuilder>();
        services.AddScoped<SectionStates>();
        services.AddScoped<SectionChanges>();
        services.AddScoped<DocumentLiveSections>();
        services.AddScoped<IDocumentLiveSections>(provider => provider.GetRequiredService<DocumentLiveSections>());
        services.AddScoped<SectionNotifier>();
        services.AddScoped<ProjectPosts>();
        services.AddScoped<ISourceReadabilityListener>(provider => provider.GetRequiredService<SectionNotifier>());
        services.AddScoped<ResponsiblePeople>();
        services.AddScoped<SuggestionViewBuilder>();
        services.AddScoped<SuggestionResolver>();
        services.AddSingleton<TemplateCatalog>();
        services.AddScoped<TemplateInstantiator>();
        services.AddScoped<IWorkspaceTemplateRepository, WorkspaceTemplateRepository>();
        services.AddScoped<WorkspaceTemplates>();
        services.AddScoped<TemplateViews>();

        // Projects' channels (CONTRACTS C47); the worker sends their posts.
        services.AddChannels<LiveSectionsDbContext>();

        // Section runs.
        services.AddScoped<SectionInputGatherer>();
        services.AddScoped<DeletionLedger>();
        services.AddScoped<PeopleSuggestionWaits>();
        services.AddScoped<SectionReviews>();
        services.AddScoped<RejectedChanges>();
        services.AddScoped<SectionPatchApplier>();
        services.AddScoped<SectionEntries>();
        services.AddScoped<SectionWriter>();
        services.AddScoped<SectionRunner>();

        services.AddScoped<IJobHandler, CheckSourceJobHandler>();
        services.AddScoped<IJobHandler, RunSectionJobHandler>();

        services.AddSingleton<SnapshotPruneClock>();
        services.AddScheduledSweep<SourceCheckSweep>();
        services.AddScheduledSweep<SectionRhythmSweep>();
        services.AddScheduledSweep<SectionPlacementSweep>();
        services.AddScheduledSweep<SnapshotPruneSweep>();
        services.AddScheduledSweep<SuggestionOrphanSweep>();

        return services;
    }
}
