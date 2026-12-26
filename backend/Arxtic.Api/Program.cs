using Arxtic.Api.Endpoints;
using Arxtic.Api.Mcp;
using Arxtic.Api.SignIn;
using Arxtic.Api.Startup;
using Arxtic.Api.Telemetry;
using Arxtic.Application.Agents;
using Arxtic.Application.Common;
using Arxtic.Application.Collaboration;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Application.Worker;
using Arxtic.Domain.Projects;
using Arxtic.Infrastructure.AI;
using Arxtic.Infrastructure.Archives;
using Arxtic.Infrastructure.Assistant;
using Arxtic.Infrastructure.Collab;
using Arxtic.Infrastructure.Collaboration;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Database;
using Arxtic.Infrastructure.Documents;
using Arxtic.Infrastructure.LiveSections;
using Arxtic.Infrastructure.Projects;
using Arxtic.Infrastructure.Retrieval;
using Arxtic.Infrastructure.Sources;
using Arxtic.Infrastructure.Tools;
using Arxtic.Infrastructure.Users;
using Arxtic.Infrastructure.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Ai;
using Jagveer.Platform.Runtime.Channels;
using Jagveer.Platform.Runtime.Database;
using Jagveer.Platform.Runtime.Downloads;
using Jagveer.Platform.Runtime.Email;
using Jagveer.Platform.Runtime.Handlers;
using Jagveer.Platform.Runtime.Hosting;
using Jagveer.Platform.Runtime.Keys;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.Problems;
using Jagveer.Platform.Runtime.Push;
using Jagveer.Platform.Runtime.RateLimits;
using Jagveer.Platform.Runtime.Reports;
using Jagveer.Platform.Runtime.Settings;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.Extensions.Options;
using System.Text.Json.Serialization;

// The PDF reader's child process (Sources:Pdf): one PDF on stdin, its text on stdout, nothing else of the server.
if (args is ["--healthcheck" or "--wait-for-api", ..])
{
    return await ContainerProbe.RunAsync(args);
}

if (args is [PdfTextExtractor.ChildArgument])
{
    using var stdin = Console.OpenStandardInput();
    using var stdout = Console.OpenStandardOutput();
    return PdfTextExtractor.RunChild(stdin, stdout, Console.Error);
}

// A refused startup (an invalid setting, an unreachable database) exits 1 with one line saying why, rather than as an
// unhandled exception, which aborts the process (and, as PID 1 in a container, exits 139).
IConfiguration? configuration = null;
try
{
    var builder = WebApplication.CreateBuilder(args);
    configuration = builder.Configuration;

    // Optional free-form settings, loaded last so they override everything else. The Helm chart mounts
    // config.extraAppSettings here; it is how deployments supply nested values that are awkward as environment variables.
    builder.Configuration.AddJsonFile(
        Path.Combine(builder.Environment.ContentRootPath, "config", "appsettings.extra.json"),
        optional: true,
        reloadOnChange: false);

    // The chart's migration Job ends here. It has the database's settings alone.
    builder.Services.AddArxticDatabase(builder.Configuration);
    if (await builder.MigrateOnlyAsync())
        return 0;

    var instance = InstanceConfigurationReader.ReadProduct(builder.Configuration, "arxtic", ["apiKeys", "mcp", "connectors", "publicPages", "push"]);

    // Access tokens carry the workspaces claim, so they can reach about 12 KB (50 workspaces). Kestrel's default
    // 32 KB for all request headers fits that; 64 KB leaves room for cookies and stays above the frontend nginx's
    // large_client_header_buffers (32k per header line).
    builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestHeadersTotalSize = 64 * 1024);

    var appOptions = builder.Configuration.GetSection(AppOptions.SectionName).Get<AppOptions>() ?? new AppOptions();
    builder.Services.AddOptions<AppOptions>().Bind(builder.Configuration.GetSection(AppOptions.SectionName)).ValidateOnStart();

    // Enums are strings. Documents (a version's content, a public page) nest deeper than the default 64 levels allow.
    builder.Services.ConfigureHttpJsonOptions(options =>
    {
        options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        options.SerializerOptions.MaxDepth = HttpCollabClient.MaxJsonDepth;
    });

    // What every app has: the shared settings of docs/shared-settings.md.
    builder.Services
        .AddHosting<UsersDbContext>(builder.Configuration)
        .AddProblems(problems => problems
            .Map<OutboundException>(refused => new SourceReadException(refused.Message))
            .Map<SourceBusyException>(busy => new RuleException(503, busy.Message)))
        // MediatR doesn't find post-processors by itself.
        .AddHandlers(typeof(AppOptions).Assembly, mediator => mediator
            .AddRequestPostProcessor<ShareInvitations>()
            .AddRequestPostProcessor<GroupShareInvitations>())
        .AddAccounts<UsersDbContext>(builder.Configuration, "arxtic")
        .AddPurchases(builder.Configuration, part => part == "assistant")
        .AddRateLimits(builder.Configuration)
        .AddDownloads()
        .AddOutbound(builder.Configuration)
        .AddAppSecret(builder.Configuration);
    builder.Services
        .AddSignIn()
        .AddApiKeys<ApiKeyRules>("arxtic_key_", AgentScopes.All)
        .AddConnections<ConnectionCheck>(instance.Instance.Name ?? "Arxtic", instance.Enabled("connectors"), AgentScopes.OAuthNames);
    builder.Services.AddSingleton(instance);
    builder.Services.AddScoped<AgentCallers>();
    if (instance.Enabled("mcp"))
        builder.Services.AddTools(instance);

    // Traces and metrics over OTLP (Telemetry:*; off until Telemetry:OtlpEndpoint is set)
    builder.Services.AddArxticTelemetry(builder.Configuration, appOptions);

    builder.Services.AddWorkspaces();
    builder.Services.AddScoped<IProjectRepository, ProjectRepository>();

    // Documents (Collab:* for the collab service)
    builder.Services.AddDocuments(builder.Configuration, new SharingOptions { PublicPages = instance.Enabled("publicPages") });

    // AI (Ai:Provider none|gemini|vertex|openai|anthropic) and the live section prompt, patch and source services
    builder.Services.AddArxticAi(builder.Configuration);

    // Sources: repositories, connectors, checks and snapshots (Sources:*)
    builder.Services.AddSources(builder.Configuration);
    builder.Services.AddScoped<ConnectTrips>();

    // Live sections, suggestions and the jobs, handlers and sweeps that run them (LiveSections:*)
    builder.Services.AddLiveSections(builder.Configuration);

    // Retrieval over long sources: embeddings, chunks and their job (Retrieval:*; off by default)
    builder.Services.AddRetrieval(builder.Configuration);

    // The tool layer MCP and the assistant share (Tools:*)
    builder.Services.AddArxticTools(builder.Configuration);

    // Comments, mentions, notifications and people's suggestions
    builder.Services.AddCollaboration();

    // The assistant: its runs, and in the API its queue (Assistant:*)
    builder.Services.AddAssistant(builder.Configuration, appOptions.ServesApi);

    // Project and workspace archives: zip exports and imports, their jobs and expiry (Archives:*)
    builder.Services.AddArchives(builder.Configuration, appOptions.RunsWorker);

    // Worker services (App:Role worker or all). Job kinds register IJobHandler, scheduled work IScheduledSweep.
    builder.Services.AddOptions<WorkerOptions>().Bind(builder.Configuration.GetSection("Worker")).ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<WorkerOptions>, WorkerOptionsValidator>();
    if (appOptions.RunsWorker)
    {
        builder.Services.AddHostedService<JobProcessorService>();
        builder.Services.AddHostedService<ScheduleSweepService>();
        builder.Services.AddChannelWorker<LiveSectionsDbContext>();
        // Follows Accounts: deleted people and Teams, and charges that still have to be sent.
        builder.Services.AddAccountsWorker<UsersDbContext>();
        // What people hear by email, which Accounts sends.
        builder.Services.AddNotificationEmails<UnseenNotifications>().AddDigests<UsersDbContext, DigestWriter>();
        // And on their phones and computers.
        builder.Services.AddPushWorker<UsersDbContext>();
    }

    var app = builder.Build();

    if (appOptions.ServesApi)
        await app.MigrateAtStartAsync();
    app.LogOptionalIntegrations();

    app.UseHosting();
    app.UseProblems();
    app.UseAccounts();
    app.MapHealth();
    app.MapConnections();
    app.MapApiKeys();
    app.MapConfig("Arxtic", instance, WebSettings.Read);
    app.MapPush();
    app.MapReports();
    app.MapSettings();
    if (instance.Enabled("mcp"))
        app.MapTools();

    // All API endpoints under /api prefix to match ingress routing
    var api = app.MapGroup("/api");
    api.MapJobEndpoints();
    // The connector catalog and OAuth sign-in (/api/connectors/...)
    api.MapConnectorEndpoints();
    // Connecting GitHub through the GitHub App (/api/connectors/github/...)
    api.MapGitHubAppEndpoints();
    // Anonymous source hooks (/api/hooks/...): limited per client address before anything else
    api.MapHookEndpoints();
    // Shared documents, link redemption (and more on the returned /shared/documents/{id} group)
    var sharedDocument = api.MapSharedEndpoints();

    // Content lives in a workspace: /api/workspaces/{slug}/projects/{projectId}/...
    var workspaceScoped = api.MapWorkspaceEndpoints();
    var projectScoped = workspaceScoped.MapProjectEndpoints();
    workspaceScoped.MapWorkspaceSourceEndpoints();
    projectScoped.MapSourceEndpoints();
    projectScoped.MapSourceHookEndpoints();
    projectScoped.MapInboundEmailEndpoints();
    projectScoped.MapCredentialEndpoints();
    projectScoped.MapChannel<ProjectChannelAccess>("/channel");
    projectScoped.MapProjectReviewEndpoints();
    workspaceScoped.MapDocumentEndpoints();
    workspaceScoped.MapDocumentReviewEndpoints();
    workspaceScoped.MapWeeklyReportEndpoints();
    workspaceScoped.MapLiveSectionEndpoints();
    workspaceScoped.MapCommentEndpoints();
    workspaceScoped.MapAssistantEndpoints();
    workspaceScoped.MapAskEndpoints();
    api.MapNotificationEndpoints();
    sharedDocument.MapSharedCommentEndpoints(api);
    workspaceScoped.MapEmbedEndpoints(sharedDocument);
    workspaceScoped.MapArchiveEndpoints(api);

    app.Run();
    return 0;
}
catch (Exception ex) when (System.Reflection.Assembly.GetEntryAssembly() == typeof(Program).Assembly)
{
    // Only when this is the process: in tests, WebApplicationFactory runs this entry point and expects its failures.
    Console.Error.WriteLine($"Startup failed: {StartupTasks.DescribeFailure(ex, configuration)}");
    return 1;
}
