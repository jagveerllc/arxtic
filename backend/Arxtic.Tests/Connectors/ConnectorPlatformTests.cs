using System.Net;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Pipeline;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Commands;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Infrastructure.Sources;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using FluentValidation;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors;

/// <summary>
/// The connector platform (CONTRACTS C31): keyed registration, rate limits that postpone a check, and the messages a
/// check records when a credential is missing or refused.
/// </summary>
public class ConnectorPlatformTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ConnectorTypes_AreAppendedInContractOrder()
    {
        Enum.GetNames<ConnectorType>().Should().Equal(
            "StaticDoc", "GitHub", "Api", "Rss", "Manual", "WebPage", "GoogleDrive", "Notion", "Slack", "Jira", "Linear", "InboundEmail", "Confluence");
        Enum.GetNames<ConnectorType>().Should().OnlyContain(name => name.Length <= 20, "stored in a 20-character column");
        ConnectorProviders.SlugOf(ConnectorType.GoogleDrive).Should().Be("google");
        ConnectorProviders.NameOf(ConnectorType.GoogleDrive).Should().Be("Google");
        ConnectorProviders.SlugOf(ConnectorType.InboundEmail).Should().BeNull("inbound email has no credential");
        ConnectorProviders.TryParse("LINEAR", out var linear).Should().BeTrue();
        linear.Should().Be(ConnectorType.Linear);
        ConnectorProviders.TryParse("webpage", out _).Should().BeFalse();
    }

    [Fact]
    public void TheStubsFixtures_AreLinkedIntoTheTests()
    {
        // C41.4: one set per provider, served by test/connector-stub and read by the backend's connector tests.
        var items = Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "example", "items.json");

        File.Exists(items).Should().BeTrue();
        using var json = JsonDocument.Parse(File.ReadAllText(items));
        json.RootElement.GetProperty("items").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public void Factory_ResolvesEachRegisteredConnectorByItsType()
    {
        using var provider = SourcesServices().BuildServiceProvider();
        using var scope = provider.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IConnectorFactory>();

        factory.GetConnector(ConnectorType.WebPage).Should().BeOfType<WebPageConnector>();
        factory.GetConnector(ConnectorType.GitHub).Should().BeOfType<GitHubConnector>();
        factory.GetConnector(ConnectorType.Manual).Should().BeOfType<ManualConnector>();
        factory.GetConnector(ConnectorType.GoogleDrive).Should().BeOfType<Arxtic.Infrastructure.Connectors.Google.GoogleDriveConnector>();
        factory.GetConnector(ConnectorType.Notion).Should().BeOfType<Arxtic.Infrastructure.Connectors.Notion.NotionConnector>();
        factory.Types.Should().Equal(ConnectorType.StaticDoc, ConnectorType.GitHub, ConnectorType.Api, ConnectorType.Rss,
            ConnectorType.Manual, ConnectorType.WebPage, ConnectorType.GoogleDrive, ConnectorType.Notion, ConnectorType.Slack, ConnectorType.Jira, ConnectorType.Linear, ConnectorType.InboundEmail,
            ConnectorType.Confluence);
        factory.Supports((ConnectorType)99).Should().BeFalse();
        var act = () => factory.GetConnector((ConnectorType)99);
        act.Should().Throw<NotSupportedException>().WithMessage("Connector type '99' is not supported.");
    }

    [Fact]
    public void Factory_AConnectorRegistersWithOneLine()
    {
        var services = SourcesServices();
        services.AddConnector<ExampleConnector>(ConnectorType.InboundEmail);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var factory = scope.ServiceProvider.GetRequiredService<IConnectorFactory>();

        factory.GetConnector(ConnectorType.InboundEmail).Should().BeOfType<ExampleConnector>();
        factory.Supports(ConnectorType.InboundEmail).Should().BeTrue();
        factory.GetConnector(ConnectorType.InboundEmail).Describe().Label.Should().Be("Example");
        ConnectorCatalog.Describe(factory).Select(d => d.Type).Should().Equal(ConnectorType.StaticDoc, ConnectorType.GitHub, ConnectorType.Api,
            ConnectorType.Rss, ConnectorType.Manual, ConnectorType.WebPage, ConnectorType.GoogleDrive, ConnectorType.Notion, ConnectorType.Slack, ConnectorType.Jira, ConnectorType.Linear, ConnectorType.InboundEmail,
            ConnectorType.Confluence);
        new ScriptedConnector().As<ISourceConnector>().Invoking(c => c.Describe()).Should().Throw<NotSupportedException>(
            "a connector without a catalog entry is left out of the catalog");
    }

    [Fact]
    public async Task CreatingASourceOfATypeWithNoConnector_IsAValidationError()
    {
        const string sub = "user|caller";
        var sources = new InMemorySourceRepository();
        using var provider = SourcesServices().BuildServiceProvider();
        using var scope = provider.CreateScope();
        var handler = new CreateSourceCommandHandler(sources, scope.ServiceProvider.GetRequiredService<IConnectorFactory>(),
            new InMemoryUserRepository(new User(sub, "Caller", "caller@example.com")), FakeAccessControl.Allow(), TestCredentials.App(), TestStorage.Of(sources), TimeProvider.System,
            Options.Create(new SourcesOptions()), NullLogger<CreateSourceCommandHandler>.Instance);

        var act = () => handler.Handle(new CreateSourceCommand(Guid.NewGuid(), (ConnectorType)99, "Team", """{"channel":"C1"}""", sub), default);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be("This server has no 99 connector.");
        sources.Sources.Should().BeEmpty();
    }

    [Fact]
    public async Task ARateLimitedCheck_IsBusy_WithTheProvidersDelay()
    {
        var (checker, connector, source, snapshots) = Checker();
        connector.Throws(SourceBusyException.RateLimited("Notion", TimeSpan.FromMinutes(5)));

        var result = await checker.CheckAsync(source.Id, SourceCheckReason.Schedule);

        result.Outcome.Should().Be(SourceCheckOutcome.Busy);
        result.RetryAfter.Should().Be(TimeSpan.FromMinutes(5));
        result.Error.Should().Be("Notion is rate-limiting requests; the check will be retried.");
        snapshots.Snapshots.Should().BeEmpty();
        source.HealthStatus.Should().Be(HealthStatus.Unknown, "a rate limit isn't the source's fault");
    }

    [Fact]
    public async Task ARateLimitLongerThan15Minutes_FailsTheCheck()
    {
        var (checker, connector, source, snapshots) = Checker();
        connector.Throws(SourceBusyException.RateLimited("Slack", TimeSpan.FromMinutes(40)));

        var result = await checker.CheckAsync(source.Id, SourceCheckReason.Schedule);

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be("Rate-limited by Slack until 2026-11-25 12:40 UTC.");
        snapshots.Snapshots.Should().ContainSingle().Which.Error.Should().Be(result.Error);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(20, 1)]
    [InlineData(300, 5)]
    [InlineData(900, 15)]
    [InlineData(3600, 15)]
    public void ABusyCheck_IsPostponedByTheLongerOfAMinuteAndRetryAfter_AtMost15(int? retryAfterSeconds, int minutes)
    {
        var result = new SourceCheckResult(Guid.NewGuid(), null, SourceCheckOutcome.Busy, null, [], "busy",
            retryAfterSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);

        CheckSourceJobHandler.Postponement(result).Should().Be(TimeSpan.FromMinutes(minutes));
    }

    [Fact]
    public async Task CredentialProblems_FailTheCheck_WithWhatToDo()
    {
        foreach (var (thrown, message) in new (Exception, string)[]
                 {
                     (new CredentialMissingException(ConnectorType.GoogleDrive), "Connect Google in this project's sources."),
                     (new CredentialRejectedException(ConnectorType.Jira, "invalid_grant"), "Reconnect Jira: invalid_grant.")
                 })
        {
            var (checker, connector, source, _) = Checker();
            connector.Throws(thrown);

            var result = await checker.CheckAsync(source.Id, SourceCheckReason.Schedule);

            result.Outcome.Should().Be(SourceCheckOutcome.Failed);
            result.Error.Should().Be(message);
        }
    }

    [Fact]
    public async Task GitHub_ReadsTheProjectsCredentialThroughCredentialAccess()
    {
        var projectId = Guid.NewGuid();
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.AbsolutePath.Contains("/commits/")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("1111111111111111111111111111111111111111") }
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes("# Readme")) }),
                    Encoding.UTF8, "application/json")
            });
        var credentials = new FakeCredentialAccess().With(projectId, ConnectorType.GitHub, null, CredentialKind.GitHubApp, "42",
            """{"repositories":["acme/widgets"]}""");
        var connector = TestGitHub.Connector(handler, credentials);

        var fetch = await connector.FetchAsync(new Source(projectId, ConnectorType.GitHub, "Repo", """{"owner":"acme","repo":"widgets"}"""), null, default);

        fetch.Text.Should().Be("# Readme");
        handler.Requests.Should().OnlyContain(r => r.Headers.Authorization!.ToString() == "Bearer ghs_app_42");

        var anonymous = TestGitHub.Connector(handler);
        handler.Requests.Clear();
        await anonymous.FetchAsync(new Source(Guid.NewGuid(), ConnectorType.GitHub, "Repo", """{"owner":"acme","repo":"widgets"}"""), null, default);
        handler.Requests.Should().OnlyContain(r => r.Headers.Authorization == null, "without a credential, public repositories only");
    }

    [Fact]
    public async Task GitHub_ACredentialThatNeedsReconnecting_FailsTheCheck()
    {
        var projectId = Guid.NewGuid();
        var credentials = new FakeCredentialAccess().Throws(projectId, ConnectorType.GitHub,
            new ConnectAgainException("GitHub (acme)"));
        var connector = TestGitHub.Connector(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)), credentials);

        var act = () => connector.FetchAsync(new Source(projectId, ConnectorType.GitHub, "Repo", """{"owner":"acme","repo":"widgets"}"""), null, default);

        (await act.Should().ThrowAsync<ConnectAgainException>()).WithMessage("GitHub (acme) isn't connected any more. Connect it again.");
    }

    private static (SourceChecker Checker, ScriptedConnector Connector, Source Source, InMemorySourceSnapshotRepository Snapshots) Checker()
    {
        var workspace = TestWorkspaces.Personal();
        var project = new Project("Research", workspace.Id, Guid.NewGuid());
        var source = new Source(project.Id, ConnectorType.Notion, "Wiki", """{"pageId":"p1"}""");
        var projects = new InMemoryProjectRepository();
        projects.Projects.Add(project);
        var workspaces = new InMemoryWorkspaceRepository();
        workspaces.Workspaces.Add(workspace);
        var snapshots = new InMemorySourceSnapshotRepository();
        var connector = new ScriptedConnector();
        var checker = new SourceChecker(new InMemorySourceRepository(source), snapshots, new FakeConnectorFactory(connector), projects,
            workspaces, new ReadabilityLog(), Options.Create(new SourcesOptions()), new ManualTimeProvider(Start),
            NullLogger<SourceChecker>.Instance);
        return (checker, connector, source, snapshots);
    }

    /// <summary>What <c>AddSources</c> registers, without the database.</summary>
    private static ServiceCollection SourcesServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TestCredentials.App());
        services.AddSources(new ConfigurationBuilder().Build());
        services.AddOutbound(new ConfigurationBuilder().Build());
        // AddSources registers the database repositories; these tests resolve only connectors.
        services.AddSingleton<IProjectAccountRepository>(new FakeOutsideAccounts());
        services.AddSingleton<Arxtic.Application.Sources.InboundEmail.IInboundEmailStore>(new InMemoryInboundEmailStore());
        return services;
    }

    private sealed class ExampleConnector : ISourceConnector
    {
        public Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken) =>
            Task.FromResult(ConnectorFetch.Content("text", "text/plain"));

        public Task<HealthStatus> CheckHealthAsync(Source source, CancellationToken cancellationToken) => Task.FromResult(HealthStatus.Healthy);

        public ConnectorDescriptor Describe() => new(ConnectorType.InboundEmail, "Example", ConnectorGroup.Docs, "notion", CredentialNeed.Required,
            [CredentialKind.Token], [new ConfigField("pageId", "Page", ConfigFieldKind.Text, Required: true)], [], AppHook: false,
            ListsItems: false, CheckInterval.Daily, Available: true);
    }
}
