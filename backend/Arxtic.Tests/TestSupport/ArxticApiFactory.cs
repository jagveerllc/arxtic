using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Infrastructure.Users;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Keys;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Arxtic.Tests.TestSupport;

/// <summary>
/// Hosts the real API in memory. Settings are applied with <c>UseSetting</c> so Program.cs sees them while it
/// registers services. Accounts is <see cref="FakeAccounts"/>, and sign-in accepts <see cref="OidcTestTokens"/>'s tokens.
/// By default there is no database: <c>Database:Migrate=skip</c>, a connection string that is never opened, and users,
/// workspaces, API keys, usage and the activity log in memory. Disposing it lets the host be collected (<c>TestHostReleaseTests</c>).
/// </summary>
public sealed class ArxticApiFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings;
    private readonly Action<IServiceCollection>? _configureServices;
    private readonly SqliteConnection? _sharedTables;

    public ArxticApiFactory(
        Dictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configureServices = null,
        bool inMemoryUsers = true)
    {
        _settings = settings ?? [];
        _configureServices = configureServices;
        InMemoryUsers = inMemoryUsers;
        _sharedTables = inMemoryUsers ? SqliteUsersDb.Create() : null;
    }

    public InMemoryUserRepository Users { get; } = new();

    public InMemoryWorkspaceRepository Workspaces { get; } = new();

    public FakeAccounts Accounts { get; } = new();

    /// <summary>What was reserved and charged, without a database. With one it goes to <see cref="Accounts"/>.</summary>
    public RecordingUsageMeter Usage { get; } = new();
    public InMemoryModelCallCounter ModelCalls { get; } = new();

    /// <summary>The activity log (C50), which every change to who has access writes to.</summary>
    public InMemoryWorkspaceActivityRepository Activity { get; } = new();

    /// <summary>Groups people share with (C16.8), which every sharing dialog reads.</summary>
    public InMemoryShareGroupRepository ShareGroups { get; } = new();

    /// <summary>The assistant's runs (its queue runs in every API process, so never against the unused database).</summary>
    public InMemoryAssistantRunRepository AssistantRuns { get; } = new();

    private bool InMemoryUsers { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // "Testing" skips appsettings.Development.json, so tests see the shipped defaults.
        builder.UseEnvironment("Testing");
        builder.UseSetting("Database:Migrate", "skip");
        builder.UseSetting("ConnectionStrings:Database", "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused");

        foreach (var (key, value) in FakeAccounts.Settings.Concat(_settings))
            builder.UseSetting(key, value);

        builder.ConfigureTestServices(services =>
        {
            if (InMemoryUsers)
            {
                services.AddScoped(_ => SharedTables());
                services.AddSingleton<IUserRepository>(Users);
                services.AddSingleton<IWorkspaceRepository>(Workspaces);
                services.AddSingleton<ISignInStore>(new InMemorySignInStore(Users, Workspaces));
                services.AddSingleton<IDeletedAccounts>(new NoDeletedAccounts());
                services.RemoveAll<KnownWorkspaces>();
                services.AddSingleton<IUsageMeter>(Usage);
                services.AddSingleton<IModelCallCounter>(ModelCalls);
                services.AddSingleton<IWorkspaceActivityRepository>(Activity);
                services.AddSingleton<Arxtic.Domain.Documents.IShareGroupRepository>(ShareGroups);
            }
            // A handler that expires has a timer, which holds the disposed host for minutes.
            services.ConfigureHttpClientDefaults(clients => clients.SetHandlerLifetime(Timeout.InfiniteTimeSpan));
            services.AddHttpClient("accounts").ConfigurePrimaryHttpMessageHandler(() => Accounts);
            services.AddSingleton<Arxtic.Domain.Assistant.IAssistantRunRepository>(AssistantRuns);
            _configureServices?.Invoke(services);
        });
    }

    /// <summary>The API keys that are there, without a database.</summary>
    public IReadOnlyList<ApiKey> ApiKeys()
    {
        using var db = SharedTables();
        return db.Set<ApiKey>().AsNoTracking().ToList();
    }

    public void Add(ApiKey key)
    {
        using var db = SharedTables();
        db.Add(key);
        db.SaveChanges();
    }

    private UsersDbContext SharedTables() => SqliteUsersDb.Open(_sharedTables!);

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _sharedTables?.Dispose();
    }

    /// <summary>A client signed in as <paramref name="sub"/>, whose token lists <paramref name="workspaces"/> (entries of
    /// <see cref="TestWorkspaces"/>).</summary>
    public HttpClient SignedIn(string sub, string name, params string[] workspaces)
    {
        Accounts.Memberships[sub] = TestWorkspaces.Claim(workspaces);
        return OidcTestTokens.Client(this, OidcTestTokens.Token(sub, Accounts.Memberships[sub], name: name));
    }

    /// <summary>The same, in no workspace, with a client of these <paramref name="options"/> (no redirects, no cookies).</summary>
    public HttpClient SignedIn(string sub, string name, WebApplicationFactoryClientOptions options)
    {
        var client = CreateClient(options);
        client.DefaultRequestHeaders.Authorization = new("Bearer", OidcTestTokens.Token(sub, name: name));
        return client;
    }
}
