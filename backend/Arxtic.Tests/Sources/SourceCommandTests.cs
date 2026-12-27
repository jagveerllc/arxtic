using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Commands;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Sources;

/// <summary>Create and update rules: the default interval under a floor, secrets kept only for the same destination.</summary>
public class SourceCommandTests
{
    private const string Sub = "user|caller";
    private readonly InMemoryUserRepository _users = new(new User(Sub, "Caller", "caller@example.com"));
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemorySourceSnapshotRepository _snapshots = new();
    private readonly FakeCredentialAccess _credentials = new();
    private readonly RealConnectors _connectors;

    public SourceCommandTests() => _connectors = new RealConnectors(_credentials);

    private CreateSourceCommandHandler Create(FakeAccessControl? access = null, WorkspaceStorage? storage = null) =>
        new(_sources, _connectors, _users, access ?? FakeAccessControl.Allow(), TestCredentials.App(), storage ?? TestStorage.Of(_sources), TimeProvider.System,
            Options.Create(new SourcesOptions()), NullLogger<CreateSourceCommandHandler>.Instance);

    private UpdateSourceCommandHandler Update(FakeAccessControl? access = null, WorkspaceStorage? storage = null) =>
        new(_sources, _snapshots, _connectors, _users, access ?? FakeAccessControl.Allow(), TestCredentials.App(), storage ?? TestStorage.Of(_sources),
            Options.Create(new SourcesOptions()), TimeProvider.System, NullLogger<UpdateSourceCommandHandler>.Instance);

    private static FakeAccessControl WeeklyFloor
    {
        get
        {
            var access = FakeAccessControl.Allow();
            TestWorkspaces.SetPlan(access.Workspace, TestWorkspaces.Limited(EntitlementKeys.Limits.MinCheckInterval, 10080));
            return access;
        }
    }

    [Fact]
    public async Task WithoutAnInterval_TheDefaultIsRaisedToTheFloor()
    {
        var source = await Create(WeeklyFloor).Handle(
            new CreateSourceCommand(Guid.NewGuid(), ConnectorType.Rss, "Feed", """{"feedUrl":"https://example.com/feed"}""", Sub), default);

        source.CheckInterval.Should().Be(CheckInterval.Weekly);
    }

    [Fact]
    public async Task WithoutAFloor_TheDefaultIsDaily_AndAnExplicitIntervalUnderTheFloorIsRefused()
    {
        (await Create().Handle(new CreateSourceCommand(Guid.NewGuid(), ConnectorType.Rss, "Feed", """{"feedUrl":"https://example.com/feed"}""", Sub), default))
            .CheckInterval.Should().Be(CheckInterval.Daily);

        var act = () => Create(WeeklyFloor).Handle(
            new CreateSourceCommand(Guid.NewGuid(), ConnectorType.Rss, "Feed", """{"feedUrl":"https://example.com/feed"}""", Sub, CheckInterval.Daily), default);
        await act.Should().ThrowAsync<CheckIntervalTooShortException>();
    }

    [Fact]
    public async Task TheSameSettingsInOneProject_AreRefused_NamingTheSourceThatHasThem()
    {
        var project = Guid.NewGuid();
        Task<Source> CreateIn(Guid projectId, ConnectorType type, string config) =>
            Create().Handle(new CreateSourceCommand(projectId, type, "Prices", config, Sub), default);
        var first = await CreateIn(project, ConnectorType.WebPage, """{"url":"https://example.com/pricing","selector":"#plans"}""");

        var refused = await Assert.ThrowsAsync<SourceExistsException>(
            () => CreateIn(project, ConnectorType.WebPage, """{ "selector": "#plans", "url": "https://example.com/pricing" }"""));

        Assert.Equal(409, refused.Status);
        Assert.Contains("\"Prices\"", refused.Message);
        Assert.Equal(first.Id, refused.Extensions!["sourceId"]);
        await CreateIn(project, ConnectorType.WebPage, """{"url":"https://example.com/pricing"}""");
        await CreateIn(Guid.NewGuid(), ConnectorType.WebPage, """{"url":"https://example.com/pricing","selector":"#plans"}""");
        await CreateIn(project, ConnectorType.Manual, """{"text":"Pro is $20"}""");
        await CreateIn(project, ConnectorType.Manual, """{"text":"Pro is $20"}""");
    }

    [Fact]
    public async Task Create_StoresSecretsEncrypted_AndStillKnowsTheSameSettings()
    {
        var project = Guid.NewGuid();
        const string config = """{"owner":"acme","repo":"widgets","token":"ghp_secret"}""";

        var source = await Create().Handle(new CreateSourceCommand(project, ConnectorType.GitHub, "Repo", config, Sub), default);

        source.ConnectionConfig.Should().Contain("\"repo\":\"widgets\"").And.NotContain("ghp_secret");
        Opened(source).Should().Be(config);
        await Assert.ThrowsAsync<SourceExistsException>(
            () => Create().Handle(new CreateSourceCommand(project, ConnectorType.GitHub, "Again", config, Sub), default));
    }

    [Fact]
    public async Task ANoteOrAnUploadedDocument_NeedsRoomInTheWorkspacesStorage()
    {
        var access = FakeAccessControl.Allow();
        TestWorkspaces.SetPlan(access.Workspace, TestWorkspaces.Limited(EntitlementKeys.Limits.StorageMb, 1));
        var project = new Project("Research", access.Workspace.Id, Guid.NewGuid());
        var create = Create(access, TestStorage.Of(_sources, project));
        Task<Source> Upload(int characters) => create.Handle(new CreateSourceCommand(project.Id, ConnectorType.StaticDoc, "Report",
            JsonSerializer.Serialize(new { fileName = "report.txt", parsedContent = new string('a', characters) }), Sub, CheckInterval.Manual), default);

        await Upload(700_000);
        var refused = await Assert.ThrowsAsync<LimitReachedException>(() => Upload(400_000));

        refused.Extensions!["limit"].Should().Be("storage_mb");
        var note = await create.Handle(new CreateSourceCommand(project.Id, ConnectorType.Manual, "Notes", new string('a', 300_000), Sub), default);
        await Assert.ThrowsAsync<LimitReachedException>(
            () => create.Handle(new CreateSourceCommand(project.Id, ConnectorType.Manual, "More", new string('b', 100_000), Sub), default));
        await create.Handle(new CreateSourceCommand(project.Id, ConnectorType.Rss, "Feed", """{"feedUrl":"https://example.com/feed"}""", Sub), default);

        var update = Update(access, TestStorage.Of(_sources, project));
        Task<Source> Write(int characters) => update.Handle(new UpdateSourceCommand(project.Id, note.Id, "Notes", new string('c', characters), Sub), default);
        await Assert.ThrowsAsync<LimitReachedException>(() => Write(400_000));
        (await Write(340_000)).ConnectionConfig.Should().HaveLength(340_000, "only what it grows by needs room");

        TestWorkspaces.SetPlan(access.Workspace, TestWorkspaces.Limited(EntitlementKeys.Limits.StorageMb, 0));
        (await Write(200_000)).ConnectionConfig.Should().HaveLength(200_000, "a shorter note fits in a full workspace");
    }

    [Fact]
    public async Task ANote_HasAMostText()
    {
        Task<Source> Note(int characters) => Create().Handle(
            new CreateSourceCommand(Guid.NewGuid(), ConnectorType.Manual, "Notes", new string('a', characters), Sub), default);

        await Note(SourceChecker.MaxTextChars);
        (await FluentActions.Awaiting(() => Note(SourceChecker.MaxTextChars + 1)).Should().ThrowAsync<ValidationException>())
            .WithMessage("*at most 600,000 characters*");
    }

    [Fact]
    public async Task Update_PuttingBackTheRedactedSettings_IsNoChange()
    {
        const string stored = """{"url":"https://api.example.com/v1/rates?q=café","headers":{"Authorization":"Bearer s3cret"}}""";
        var source = Add(ConnectorType.Api, stored);
        var (dueBefore, before) = (source.NextCheckAt, source.ConnectionConfig);
        var (redacted, _) = ConnectionConfigRedactor.Redact(stored);

        // What the client got back, with its properties in another order and the text escaped differently.
        var updated = await Update().Handle(new UpdateSourceCommand(source.ProjectId, source.Id, "Rates",
            """{ "headers": {}, "url": "https://api.example.com/v1/rates?q=café" }""", Sub), default);

        redacted.Should().NotContain("s3cret");
        updated.ConnectionConfig.Should().Be(before, "the stored text is kept as it was");
        updated.NextCheckAt.Should().Be(dueBefore, "unchanged settings don't make the source due");
    }

    [Fact]
    public async Task Update_SameHost_KeepsTheHiddenHeaders()
    {
        var source = Add(ConnectorType.Api, """{"url":"https://api.example.com/v1/rates","headers":{"Authorization":"Bearer s3cret","X-Team":"blue"}}""");

        var updated = await Update().Handle(new UpdateSourceCommand(source.ProjectId, source.Id, "Rates",
            """{"url":"https://api.example.com/v2/rates","headers":{}}""", Sub), default);

        updated.ConnectionConfig.Should().Contain("/v2/rates").And.NotContain("s3cret", "a secret is stored encrypted").And.NotContain("blue");
        Opened(updated).Should().Contain("Bearer s3cret").And.Contain("\"X-Team\":\"blue\"");
    }

    [Theory]
    [InlineData(ConnectorType.Api, "url")]
    [InlineData(ConnectorType.WebPage, "url")]
    [InlineData(ConnectorType.Rss, "feedUrl")]
    public async Task AKeyInTheAddress_IsStoredEncrypted_AndStaysWithItsHost(ConnectorType type, string field)
    {
        string Settings(string url) => $$"""{"{{field}}":"{{url}}"}""";
        var project = Guid.NewGuid();
        var source = await Create().Handle(new CreateSourceCommand(project, type, "Rates", Settings("https://api.example.com/v1?key=s3cret&page=1"), Sub), default);
        Task<Source> Change(string url) => Update().Handle(new UpdateSourceCommand(project, source.Id, "Rates", Settings(url), Sub), default);

        source.ConnectionConfig.Should().Contain("page=1").And.NotContain("s3cret");
        var stored = source.ConnectionConfig;
        (await Change("https://api.example.com/v1?key=***&page=1")).ConnectionConfig.Should().Be(stored, "nothing changed");
        Opened(await Change("https://api.example.com/v1?key=***&page=2")).Should().Be(Settings("https://api.example.com/v1?key=s3cret&page=2"));
        await FluentActions.Awaiting(() => Change("https://evil.example.net/v1?key=***")).Should().ThrowAsync<InvalidConfigException>();
        await FluentActions.Awaiting(() => Create().Handle(new CreateSourceCommand(project, type, "Copy", Settings("https://api.example.com/v1?key=***"), Sub), default))
            .Should().ThrowAsync<InvalidConfigException>();
        Opened(source).Should().Contain("api.example.com").And.Contain("s3cret");
    }

    [Theory]
    [InlineData("""{"url":"https://evil.example.net/collect"}""")]
    [InlineData("""{"url":"http://api.example.com/v1/rates"}""")]
    [InlineData("""{"url":"https://api.example.com:8443/v1/rates"}""")]
    public async Task Update_AnotherSchemeHostOrPort_WithoutTheSecrets_IsRefused(string config)
    {
        var source = Add(ConnectorType.Api, """{"url":"https://api.example.com/v1/rates","headers":{"Authorization":"Bearer s3cret"}}""");

        var act = () => Update().Handle(new UpdateSourceCommand(source.ProjectId, source.Id, "Rates", config, Sub), default);

        var problem = (await act.Should().ThrowAsync<SecretRequiredException>()).Which;
        problem.Status.Should().Be(400);
        problem.Code.Should().Be("secret-required");
        problem.Keys.Should().Equal("headers");
        source.ConnectionConfig.Should().Contain("api.example.com", "nothing was saved");
    }

    [Fact]
    public async Task CreateAndUpdate_WithAWebPageSelectorPastTheCap_AreInvalidConfig()
    {
        const string config = """{"url":"https://example.com/deep","selector":"section div div div div div div"}""";

        var create = () => Create().Handle(new CreateSourceCommand(Guid.NewGuid(), ConnectorType.WebPage, "Deep", config, Sub), default);

        (await create.Should().ThrowAsync<InvalidConfigException>()).Which.Message.Should().Contain("at most 3 descendant");
        var source = Add(ConnectorType.WebPage, """{"url":"https://example.com/deep","selector":"main p"}""");
        var update = () => Update().Handle(new UpdateSourceCommand(source.ProjectId, source.Id, "Deep", config, Sub), default);
        (await update.Should().ThrowAsync<InvalidConfigException>()).Which.Code.Should().Be("invalid-config");
        source.ConnectionConfig.Should().Contain("main p", "nothing was saved");
    }

    [Theory]
    [InlineData("""{"url":"https://api.example.com/v1/rates","URL":"https://attacker.example/collect"}""")]
    [InlineData("""{"url":"https://api.example.com/v1/rates","url":"https://attacker.example/collect"}""")]
    [InlineData("""{"url":"https://api.example.com/v1/rates","headers":{"x-team":"a","X-Team":"b"}}""")]
    public async Task Update_WithRepeatedOrCaseVariantKeys_IsRefused(string config)
    {
        var source = Add(ConnectorType.Api, """{"url":"https://api.example.com/v1/rates","headers":{"Authorization":"Bearer s3cret"}}""");

        var act = () => Update().Handle(new UpdateSourceCommand(source.ProjectId, source.Id, "Rates", config, Sub), default);

        (await act.Should().ThrowAsync<InvalidConfigException>()).Which.Code.Should().Be("invalid-config");
        source.ConnectionConfig.Should().NotContain("attacker");
    }

    [Fact]
    public async Task Update_AUrlKeyInAnotherCase_IsReadAsTheConnectorReadsIt()
    {
        var source = Add(ConnectorType.Api, """{"url":"https://api.example.com/v1/rates","headers":{"Authorization":"Bearer s3cret"}}""");

        var act = () => Update().Handle(new UpdateSourceCommand(source.ProjectId, source.Id, "Rates",
            """{"Url":"https://attacker.example/collect"}""", Sub), default);

        await act.Should().ThrowAsync<SecretRequiredException>();
    }

    [Fact]
    public async Task Create_WithCaseVariantKeys_IsRefused()
    {
        var act = () => Create().Handle(new CreateSourceCommand(Guid.NewGuid(), ConnectorType.GitHub, "Repo",
            """{"owner":"acme","repo":"widgets","Repo":"other"}""", Sub), default);

        await act.Should().ThrowAsync<InvalidConfigException>();
    }

    [Fact]
    public async Task Update_AnotherHost_WithTheSecretsSentAgain_IsSaved()
    {
        var source = Add(ConnectorType.Api, """{"url":"https://api.example.com/v1/rates","headers":{"Authorization":"Bearer s3cret"}}""");

        var updated = await Update().Handle(new UpdateSourceCommand(source.ProjectId, source.Id, "Rates",
            """{"url":"https://other.example.org/rates","headers":{"Authorization":"Bearer new"}}""", Sub), default);

        Opened(updated).Should().Contain("Bearer new").And.NotContain("s3cret");
    }

    [Fact]
    public async Task Update_AnotherRepository_NeedsTheTokenAgain_ButAnotherPathDoesNot()
    {
        var source = Add(ConnectorType.GitHub, """{"owner":"acme","repo":"widgets","token":"ghp_secret"}""");

        var samePlace = await Update().Handle(new UpdateSourceCommand(source.ProjectId, source.Id, "Repo",
            """{"owner":"Acme","repo":"widgets","paths":["docs"]}""", Sub), default);
        Opened(samePlace).Should().Contain("ghp_secret");

        var act = () => Update().Handle(new UpdateSourceCommand(source.ProjectId, source.Id, "Repo",
            """{"owner":"acme","repo":"other"}""", Sub), default);
        (await act.Should().ThrowAsync<SecretRequiredException>()).Which.Keys.Should().Equal("token");

        var cleared = await Update().Handle(new UpdateSourceCommand(source.ProjectId, source.Id, "Repo",
            """{"owner":"acme","repo":"other","token":""}""", Sub), default);
        Opened(cleared).Should().NotContain("ghp_secret", "an empty secret removes it");
    }

    [Fact]
    public async Task ThroughTheGitHubApp_OnlyTheRepositoriesThePersonWhoConnectedItCanRead_MayBeAddedOrMovedTo()
    {
        // Mallory reads only acme/handbook, but acme's installation covers acme/secrets too (C35.2).
        var projectId = Guid.NewGuid();
        _credentials.With(projectId, ConnectorType.GitHub, null, CredentialKind.GitHubApp, accountId: "42",
            metadata: """{"accountLogin":"acme","repositories":["acme/handbook"],"listedBy":"mallory"}""");

        var handbook = await Create().Handle(new CreateSourceCommand(projectId, ConnectorType.GitHub, "Handbook",
            """{"owner":"acme","repo":"handbook"}""", Sub), default);
        var create = () => Create().Handle(new CreateSourceCommand(projectId, ConnectorType.GitHub, "Secrets",
            """{"owner":"acme","repo":"secrets"}""", Sub), default);
        (await create.Should().ThrowAsync<CredentialRejectedException>()).Which.Code.Should().Be("credential-rejected");
        _sources.Sources.Should().ContainSingle();

        var move = () => Update().Handle(new UpdateSourceCommand(projectId, handbook.Id, "Handbook",
            """{"owner":"acme","repo":"secrets"}""", Sub), default);
        (await move.Should().ThrowAsync<CredentialRejectedException>()).WithMessage("*acme/secrets isn't among the repositories mallory could read*");
        (await Update().Handle(new UpdateSourceCommand(projectId, handbook.Id, "The handbook", handbook.ConnectionConfig, Sub), default))
            .Name.Should().Be("The handbook");
        (await Create().Handle(new CreateSourceCommand(projectId, ConnectorType.GitHub, "Own token",
            """{"owner":"acme","repo":"secrets","token":"github_pat_own"}""", Sub), default))
            .Should().NotBeNull("a source with its own token doesn't read through the App");
    }

    /// <summary>The real API and GitHub connectors, for their settings validation and destinations (no requests).</summary>
    private sealed class RealConnectors(FakeCredentialAccess credentials) : IConnectorFactory
    {
        public ISourceConnector GetConnector(ConnectorType type) => type switch
        {
            ConnectorType.Api => TestApi.Connector(TestOutbound.None),
            ConnectorType.GitHub => TestGitHub.Connector(credentials: credentials),
            ConnectorType.Rss => new RssConnector(TestOutbound.None, TestCredentials.App(), NullLogger<RssConnector>.Instance),
            ConnectorType.WebPage => WebPages.Connector(TestOutbound.None),
            ConnectorType.Manual => new ManualConnector(NullLogger<ManualConnector>.Instance),
            _ => new ScriptedConnector()
        };
    }

    private static string? Opened(Source source) => TestCredentials.App().OpenSettings(source);

    private Source Add(ConnectorType type, string config)
    {
        var source = new Source(Guid.NewGuid(), type, "Source", config).Sealed();
        source.RecordCheck(DateTime.UtcNow, error: null, changed: true, TimeSpan.FromDays(1));
        _sources.Sources.Add(source);
        return source;
    }
}
