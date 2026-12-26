using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.Pipeline;
using Arxtic.Application.Pipeline.Runs;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Sources;
using Arxtic.Application.Usage;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Pipeline;
using Arxtic.Tests.Fakes;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Tests.Pipeline;

/// <summary>
/// Section runs with the real pipeline (runner, gatherer, applier, gate, prompt builder, patch validator, source
/// digest) through the real job processor, over in-memory stores, the in-memory collab service, a scripted model and
/// a scripted source checker.
/// </summary>
public sealed class PipelineHarness : IAsyncDisposable
{
    public LiveSectionStore Store { get; } = new();
    public InMemoryDocumentRepository Documents { get; } = new();
    public InMemorySourceRepository Sources { get; } = new();
    public InMemorySourceSnapshotRepository Snapshots { get; } = new();
    public InMemoryProjectRepository Projects { get; } = new();
    public InMemoryWorkspaceRepository Workspaces { get; } = new();
    public InMemoryUserRepository Users { get; } = new();
    public InMemoryJobRepository Jobs { get; } = new();
    public InMemorySectionRunRepository Runs { get; } = new();
    public InMemorySectionDeletionLedgerRepository Ledgers { get; } = new();
    public InMemoryDocumentDeletionLedgerRepository DocumentLedgers { get; } = new();
    public InMemoryNotificationRepository Notifications { get; } = new();

    /// <summary>What was posted to the project's channel (C47).</summary>
    public RecordingChannels Channels { get; } = new();
    public LiveCollabClient Collab { get; } = new();
    public ScriptedAiClient Ai { get; } = new();
    public ScriptedSourceChecker Checker { get; } = new();
    public RecordingUsageMeter Usage { get; } = new();
    public InMemoryModelCallCounter ModelCalls { get; } = new();
    public RateLimitService RateLimit { get; } = new(Microsoft.Extensions.Logging.Abstractions.NullLogger<RateLimitService>.Instance);
    public AiOptions AiOptions { get; } = new() { Provider = AiProvider.OpenAI, Model = "test-model", BaseUrl = "http://127.0.0.1:1/v1" };
    public LiveSectionsOptions Options { get; } = new();

    public User Owner { get; } = new("user|olivia", "Olivia", "olivia@example.com");
    public Workspace Workspace { get; }
    public Project Project { get; }

    private readonly ServiceProvider _services;

    public PipelineHarness()
    {
        Users.Users.Add(Owner);
        Workspace = Workspaces.AddTeam("Acme", Owner.Id);
        Project = new Project("Roadmap", Workspace.Id, Owner.Id);
        Projects.Projects.Add(Project);
        Store.Documents = Documents;
        Store.Sources = Sources;
        Store.Projects = Projects;
        Collab.Documents = Documents;
        Collab.AppliedChanges = Store.AppliedChanges;
        // By default a check finds nothing new.
        Checker.Returns(id => Snapshots.GetLatestSucceededAsync(id).Result is { } latest
            ? new SourceCheckResult(id, latest.Id, SourceCheckOutcome.Unchanged, latest.ContentHash, [], null)
            : new SourceCheckResult(id, null, SourceCheckOutcome.Failed, null, [], "Not reachable."));

        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(AiOptions));
        // Transient, so that a test can change what is offered.
        services.AddTransient<AiModels>();
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(Options));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new PatchValidatorOptions()));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new Arxtic.Application.Assistant.AssistantOptions()));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkerOptions()));
        services.AddSingleton<ILiveSectionRepository>(new InMemoryLiveSectionRepository(Store));
        services.AddSingleton<ISuggestionRepository>(new InMemorySuggestionRepository(Store));
        services.AddSingleton<IUpdateJobRepository>(Jobs);
        services.AddSingleton<ISectionRunRepository>(Runs);
        services.AddSingleton<ISectionDeletionLedgerRepository>(Ledgers);
        services.AddSingleton<IDocumentDeletionLedgerRepository>(DocumentLedgers);
        services.AddSingleton<INotificationRepository>(Notifications);
        services.AddSingleton<INotificationPush>(new NoPush());
        services.AddSingleton<Jagveer.Platform.Runtime.Channels.IChannels>(Channels);
        services.AddSingleton<IDocumentRepository>(Documents);
        services.AddSingleton<IDocumentReviewRepository>(new InMemoryDocumentReviewRepository { Documents = Documents });
        services.AddSingleton<Arxtic.Domain.Documents.IDocumentSharingRepository>(new InMemoryDocumentSharingRepository());
        services.AddSingleton<ISourceRepository>(Sources);
        services.AddSingleton<ISourceSnapshotRepository>(Snapshots);
        services.AddSingleton<IProjectRepository>(Projects);
        services.AddSingleton<IWorkspaceRepository>(Workspaces);
        services.AddSingleton<IUserRepository>(Users);
        services.AddSingleton<IUsageMeter>(Usage);
        services.AddSingleton<ICollabClient>(Collab);
        services.AddSingleton<IAiClient>(Ai);
        services.AddSingleton<ISourceChecker>(Checker);
        services.AddSingleton<IRateLimitService>(RateLimit);
        services.AddSingleton<ISectionPromptBuilder, SectionPromptBuilder>();
        services.AddSingleton<IPatchValidator, PatchValidator>();
        services.AddSingleton<SourceSummaryCache>();
        services.AddTransient<ISourceDigest, SourceDigest>();
        services.AddScoped<AiGenerationGate>();
        services.AddSingleton<IModelCallCounter>(ModelCalls);
        services.AddScoped<ModelCallCaps>();
        services.AddScoped<SectionChanges>();
        services.AddScoped<SectionNotifier>();
        services.AddScoped<ProjectPosts>();
        services.AddScoped<Arxtic.Application.LiveSections.Notifications.ResponsiblePeople>();
        services.AddScoped<SectionInputGatherer>();
        services.AddScoped<DeletionLedger>();
        services.AddScoped<PeopleSuggestionWaits>();
        services.AddScoped<SectionReviews>();
        services.AddScoped<RejectedChanges>();
        services.AddScoped<SectionPatchApplier>();
        services.AddScoped<SectionEntries>();
        services.AddScoped<SectionWriter>();
        services.AddScoped<SectionRunner>();
        services.AddScoped<SuggestionResolver>();
        // A person's suggestion resolved here tells its author (C20.4).
        services.AddScoped<Arxtic.Application.LiveSections.Suggestions.PersonSuggestions>();
        services.AddScoped<Arxtic.Application.LiveSections.Notifications.NotificationSender>();
        services.AddScoped<Arxtic.Application.Documents.DocumentShareGrants>();
        services.AddScoped<Arxtic.Application.Documents.IDocumentAccessResolver, Arxtic.Application.Documents.DocumentAccessResolver>();
        services.AddScoped<IJobHandler, RunSectionJobHandler>();
        services.AddScoped<IJobHandler, CheckSourceJobHandler>();
        _services = services.BuildServiceProvider();
    }

    // ---- building a document ----

    public Document AddDocument(string title = "Competitor brief")
    {
        var document = new Document(Workspace.Id, Project.Id, title, Owner.Id);
        Documents.Documents.Add(document);
        return document;
    }

    /// <summary>
    /// A section in a new document, holding <paramref name="blocks"/> (each one block of Markdown), reading the sources
    /// and <paramref name="upstream"/> sections.
    /// </summary>
    public LiveSection AddSection(
        IReadOnlyList<string> blocks, LiveSectionMode mode = LiveSectionMode.KeepCurrent, ChangesMode changes = ChangesMode.AskFirst,
        string instruction = "Keep the prices current", IReadOnlyList<LiveSection>? upstream = null, string title = "Pricing",
        params Source[] reads)
    {
        var document = AddDocument();
        var section = new LiveSection(document.Id, Workspace.Id, title, instruction, mode, changes, SectionRhythm.OnChange(),
            AddPosition.Top, Owner.Id, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(-1));
        // As the API creates inputs: each source input starts from the source's latest snapshot.
        section.SetInputs(reads.Select(s => new SectionInputSpec(SectionInputKind.Source, s.Id, SeenSnapshotId: Snapshots.GetLatestSucceededAsync(s.Id).Result?.Id))
            .Concat((upstream ?? []).Select(u => new SectionInputSpec(SectionInputKind.Section, u.Id))).ToList(), DateTime.UtcNow);
        Store.Sections.Add(section);
        Collab.Seed(document.Id, ["# Competitor brief", $"[section:{section.Id}]", .. blocks, "[/section]"]);
        return section;
    }

    public Document DocumentOf(LiveSection section) => Documents.Documents.Single(d => d.Id == section.DocumentId);

    public Source AddSource(string text, string name = "Pricing page", ConnectorType connector = ConnectorType.WebPage, IReadOnlyList<string>? items = null)
    {
        var source = new Source(Project.Id, connector, name, """{"url":"https://example.com/pricing"}""");
        Sources.Sources.Add(source);
        Snapshots.Snapshots.Add(SourceSnapshot.Succeeded(source.Id, DateTime.UtcNow.AddMinutes(-10), text, Hash(text), null, items, null, null,
            Items(items, null)));
        return source;
    }

    /// <summary>
    /// The source's content changed, as a check would record it: the snapshot lists <paramref name="items"/>, described
    /// by <paramref name="details"/> where given.
    /// </summary>
    public SourceSnapshot ChangeSource(Source source, string text, IReadOnlyList<string>? items = null, IReadOnlyList<SourceItem>? details = null)
    {
        var snapshot = SourceSnapshot.Succeeded(source.Id, DateTime.UtcNow, text, Hash(text), "- old\n+ new", items, null, null, Items(items, details));
        Snapshots.Snapshots.Add(snapshot);
        return snapshot;
    }

    private static List<SourceSnapshotItem> Items(IReadOnlyList<string>? keys, IReadOnlyList<SourceItem>? details) =>
        (keys ?? []).Select(key => details?.FirstOrDefault(d => d.Key == key) is { } d
            ? new SourceSnapshotItem(d.Key, d.Title, d.Url, d.PublishedAt, d.Text)
            : new SourceSnapshotItem(key, null, null, null, null)).ToList();

    public IReadOnlyList<string> Blocks(LiveSection section) => Collab.BlockIds(section.DocumentId, section.Id);

    // ---- running ----

    /// <summary>Queues a run and lets the job processor take one job.</summary>
    public async Task<UpdateJob> RunAsync(LiveSection section, TriggerType trigger = TriggerType.SourceChange, Guid? by = null)
    {
        var job = await Jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, section.Id, trigger, DateTime.UtcNow.AddSeconds(-1), by));
        await ProcessAsync();
        return job;
    }

    /// <summary>One cycle of the job processor (a retried job must be due: see <see cref="MakeDue"/>).</summary>
    public async Task ProcessAsync()
    {
        var processor = new JobProcessorService(
            _services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new WorkerOptions()),
            _services.GetRequiredService<ILogger<JobProcessorService>>());
        await processor.ProcessCycleAsync(CancellationToken.None);
    }

    public void MakeDue(UpdateJob job) => TestJobs.MakeDue(job);

    public T Get<T>() where T : notnull => _services.CreateScope().ServiceProvider.GetRequiredService<T>();

    public SectionRun LastRun(LiveSection section) => Runs.Runs.Where(r => r.SectionId == section.Id).Last();

    public IReadOnlyList<Suggestion> SuggestionsOf(LiveSection section) => Store.Suggestions.Where(s => s.SectionId == section.Id).ToList();

    // ---- model answers ----

    public static object Patch(string summary, params object[] edits) => new { changed = true, summary, edits };

    public static object NoPatch => new { changed = false, summary = "", edits = Array.Empty<object>() };

    public static object Replace(string block, string markdown, params string[] quotes) =>
        new { op = "replace", block, markdown, citations = quotes.Select(q => new { source = "s1", quote = q }).ToArray() };

    public static object Delete(string block, params string[] quotes) =>
        new { op = "delete", block, citations = quotes.Select(q => new { source = "s1", quote = q }).ToArray() };

    public static object InsertBefore(string block, string markdown, params string[] quotes) =>
        new { op = "insert_before", block, markdown, citations = quotes.Select(q => new { source = "s1", quote = q }).ToArray() };

    public static object InsertAfter(string block, string markdown, params string[] quotes) =>
        new { op = "insert_after", block, markdown, citations = quotes.Select(q => new { source = "s1", quote = q }).ToArray() };

    public static string Hash(string text) => SectionInputGatherer.Sha256(text);

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();
}
