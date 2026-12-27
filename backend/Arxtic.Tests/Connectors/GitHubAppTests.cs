using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors;

/// <summary>
/// GitHub on the outbound guard (CONTRACTS C35.1, C35.3): the App's JWT and installation tokens, a source's token order,
/// the requests' limits and base URL, rate limits, and the settings' validation. The App's key is made here, at run time.
/// </summary>
public sealed class GitHubAppTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly RSA Key = RSA.Create(2048);
    private static readonly string Pem = Key.ExportRSAPrivateKeyPem();

    public static GitHubOptions App(string? apiBaseUrl = null) => new()
    {
        ApiBaseUrl = apiBaseUrl ?? "https://api.github.com",
        App = new GitHubAppOptions
        {
            AppId = "1001",
            Slug = "arxtic-test",
            ClientId = "Iv1.test",
            ClientSecret = "app-client-secret",
            PrivateKey = Pem,
            WebhookSecret = "app-webhook-secret"
        }
    };

    private static string TokenAnswer(string token = "ghs_minted", string expires = "2026-11-25T13:00:00Z", string fullName = "acme/widgets") =>
        JsonSerializer.Serialize(new
        {
            token,
            expires_at = expires,
            permissions = new { contents = "read", metadata = "read" },
            repository_selection = "selected",
            repositories = new[] { new { id = 1, name = fullName.Split('/')[1], full_name = fullName, @private = true } }
        });

    private static (GitHubAppTokens Tokens, FakeHttpMessageHandler Handler, ManualTimeProvider Time) Tokens(
        Func<HttpRequestMessage, HttpResponseMessage>? respond = null, GitHubOptions? options = null)
    {
        var handler = new FakeHttpMessageHandler(respond ?? (_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(TokenAnswer(), Encoding.UTF8, "application/json")
        }));
        var http = TestOutbound.On(handler);
        var time = new ManualTimeProvider(Start);
        return (new GitHubAppTokens(http, Options.Create(options ?? App()), time, NullLogger<GitHubAppTokens>.Instance), handler, time);
    }

    // ---- The App's tokens ----

    [Fact]
    public async Task AnInstallationToken_IsAskedForWithTheAppsJwt_ForOneRepository_ReadOnly()
    {
        var (tokens, handler, _) = Tokens();

        (await tokens.ForRepositoryAsync(42, "acme", "widgets", null, default)).Should().Be("ghs_minted");

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.RequestUri!.ToString().Should().Be("https://api.github.com/app/installations/42/access_tokens");
        using var body = JsonDocument.Parse(handler.RequestBodies[0]);
        body.RootElement.GetProperty("repositories").EnumerateArray().Select(r => r.GetString()).Should().Equal("widgets");
        body.RootElement.GetProperty("permissions").GetRawText().Should().Be("""{"contents":"read","metadata":"read"}""");

        var jwt = request.Headers.Authorization!.Parameter!.Split('.');
        request.Headers.Authorization.Scheme.Should().Be("Bearer");
        Key.VerifyData(Encoding.ASCII.GetBytes($"{jwt[0]}.{jwt[1]}"), Base64Url(jwt[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .Should().BeTrue("the JWT is RS256 with the App's key");
        using var header = JsonDocument.Parse(Base64Url(jwt[0]));
        header.RootElement.GetProperty("alg").GetString().Should().Be("RS256");
        using var claims = JsonDocument.Parse(Base64Url(jwt[1]));
        claims.RootElement.GetProperty("iss").GetInt64().Should().Be(1001);
        claims.RootElement.GetProperty("iat").GetInt64().Should().Be(Start.AddSeconds(-60).ToUnixTimeSeconds());
        claims.RootElement.GetProperty("exp").GetInt64().Should().Be(Start.AddMinutes(9).ToUnixTimeSeconds());

    }

    [Fact]
    public async Task ATokenIsCached_UntilFiveMinutesBeforeItExpires()
    {
        var (tokens, handler, time) = Tokens();

        await tokens.ForRepositoryAsync(42, "acme", "widgets", null, default);
        time.Advance(TimeSpan.FromMinutes(54));
        await tokens.ForRepositoryAsync(42, "ACME", "Widgets", null, default);
        handler.Requests.Should().HaveCount(1, "the same repository, in any case, within the token's life");

        await tokens.ForRepositoryAsync(42, "acme", "gadgets", null, default).ContinueWith(_ => { });
        handler.Requests.Should().HaveCount(2, "another repository gets its own token");

        time.Advance(TimeSpan.FromMinutes(2));
        await tokens.ForRepositoryAsync(42, "acme", "widgets", null, default);
        handler.Requests.Should().HaveCount(3, "renewed five minutes before it expires");
    }

    [Fact]
    public async Task Renewing_DropsOnlyTheRefusedToken_AndMintsAnother()
    {
        var minted = 0;
        var (tokens, handler, _) = Tokens(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(TokenAnswer(token: $"ghs_{++minted}"), Encoding.UTF8, "application/json")
        });
        (await tokens.ForRepositoryAsync(42, "acme", "widgets", null, default)).Should().Be("ghs_1");

        (await tokens.RenewAsync(42, "acme", "widgets", null, "ghs_0", default)).Should().Be("ghs_1", "another check already replaced that one");
        handler.Requests.Should().HaveCount(1);

        (await tokens.RenewAsync(42, "ACME", "Widgets", null, "ghs_1", default)).Should().Be("ghs_2");
        (await tokens.ForRepositoryAsync(42, "acme", "widgets", null, default)).Should().Be("ghs_2", "the new token is cached in its place");
        handler.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "Reconnect GitHub: the GitHub App's installation is gone.")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "Reconnect GitHub: the GitHub App's installation doesn't include acme/widgets.")]
    [InlineData(HttpStatusCode.Forbidden, "Reconnect GitHub: the GitHub App's installation is suspended.")]
    public async Task AGoneOrNarrowerInstallation_IsRejected(HttpStatusCode status, string message)
    {
        var (tokens, _, _) = Tokens(_ => new HttpResponseMessage(status) { Content = new StringContent("""{"message":"x"}""") });

        var act = () => tokens.ForRepositoryAsync(42, "acme", "widgets", null, default);

        (await act.Should().ThrowAsync<CredentialRejectedException>()).WithMessage(message);
    }

    [Fact]
    public async Task ATokenForAnotherOwnersRepository_IsRejected()
    {
        var (tokens, _, _) = Tokens(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(TokenAnswer(fullName: "someone-else/widgets"), Encoding.UTF8, "application/json")
        });

        var act = () => tokens.ForRepositoryAsync(42, "acme", "widgets", null, default);

        await act.Should().ThrowAsync<CredentialRejectedException>();
    }

    [Fact]
    public async Task ARateLimit_MakesTheCheckBusy_AndARefusedKeyFailsIt()
    {
        var (limited, _, _) = Tokens(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return response;
        });
        (await limited.Invoking(t => t.ForRepositoryAsync(42, "acme", "widgets", null, default)).Should().ThrowAsync<SourceBusyException>())
            .Which.RetryAfter.Should().Be(TimeSpan.FromSeconds(30));

        var (refused, _, _) = Tokens(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        (await refused.Invoking(t => t.ForRepositoryAsync(42, "acme", "widgets", null, default)).Should().ThrowAsync<SourceReadException>())
            .WithMessage("*GitHub:App:AppId*");

        var (off, _, _) = Tokens(options: new GitHubOptions());
        await off.Invoking(t => t.ForRepositoryAsync(42, "acme", "widgets", null, default)).Should().ThrowAsync<SourceReadException>();
    }

    [Fact]
    public async Task AnInstallationsState_IsAskedForWithTheAppsJwt_AndReadFromGitHubsAnswer()
    {
        HttpResponseMessage Installation(string suspendedAt) => new(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"id":42,"account":{"login":"acme"},"suspended_at":{{suspendedAt}}}""", Encoding.UTF8, "application/json")
        };

        var (active, handler, _) = Tokens(_ => Installation("null"));
        (await active.InstallationStateAsync(42, default)).Should().Be(GitHubInstallationState.Active);
        var request = handler.Requests.Single();
        (request.Method, request.RequestUri!.ToString()).Should().Be((HttpMethod.Get, "https://api.github.com/app/installations/42"));
        request.Headers.Authorization!.Parameter!.Split('.').Should().HaveCount(3, "the App's JWT");

        var (suspended, _, _) = Tokens(_ => Installation("\"2026-12-01T00:00:00Z\""));
        (await suspended.InstallationStateAsync(42, default)).Should().Be(GitHubInstallationState.Suspended);
        var (gone, _, _) = Tokens(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        (await gone.InstallationStateAsync(42, default)).Should().Be(GitHubInstallationState.Gone);

        var (refused, _, _) = Tokens(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await refused.Invoking(t => t.InstallationStateAsync(42, default)).Should().ThrowAsync<SourceReadException>();
        var (down, _, _) = Tokens(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        await down.Invoking(t => t.InstallationStateAsync(42, default)).Should().ThrowAsync<SourceReadException>();
        var (other, _, _) = Tokens(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":7}""") });
        await other.Invoking(t => t.InstallationStateAsync(42, default)).Should().ThrowAsync<SourceReadException>("another installation's answer");
    }

    // ---- A source's token and requests ----

    private static readonly Source Widgets = new(Guid.NewGuid(), ConnectorType.GitHub, "Widgets", """{"owner":"acme","repo":"widgets"}""");

    /// <summary>An App connection's metadata whose person may read acme/widgets (C35.2).</summary>
    private const string Listed = """{"accountLogin":"acme","repositories":["acme/widgets"],"listedBy":"octocat","listedAt":"2026-11-25T12:00:00Z"}""";

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static FakeHttpMessageHandler Readme() => new(ReadmeAnswer);

    private static HttpResponseMessage ReadmeAnswer(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.Contains("/commits/")
        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("1111111111111111111111111111111111111111") }
        : new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { content = Convert.ToBase64String("# Readme"u8.ToArray()) }), Encoding.UTF8, "application/json")
        };

    [Fact]
    public async Task AnAppCredential_ReadsThroughAnInstallationTokenForTheRepository()
    {
        var handler = Readme();
        var tokens = new FakeGitHubAppTokens();
        var credentials = new FakeCredentialAccess().With(Widgets.ProjectId, ConnectorType.GitHub, null, CredentialKind.GitHubApp, accountId: "42", metadata: Listed);

        var fetch = await TestGitHub.Connector(handler, credentials, tokens).FetchAsync(Widgets, null, default);

        fetch.Text.Should().Be("# Readme");
        fetch.Openly.Should().BeFalse("the repository may be private");
        tokens.Calls.Should().Equal([(42L, "acme", "widgets")], "one token for the whole fetch");
        tokens.RepositoryIds.Should().Equal([(long?)null], "a connection made before IDs were kept mints by name");
        handler.Requests.Should().OnlyContain(r => r.Headers.Authorization!.ToString() == "Bearer ghs_app_42");
    }

    [Fact]
    public async Task AnAppCredential_ThatListedTheRepositorysId_MintsItsTokenForThatId()
    {
        var tokens = new FakeGitHubAppTokens();
        var credentials = new FakeCredentialAccess().With(Widgets.ProjectId, ConnectorType.GitHub, null, CredentialKind.GitHubApp, accountId: "42",
            metadata: """{"accountLogin":"acme","repositories":["acme/widgets"],"repositoryIds":{"acme/widgets":1296269},"listedBy":"octocat"}""");

        await TestGitHub.Connector(Readme(), credentials, tokens).FetchAsync(Widgets, null, default);

        tokens.RepositoryIds.Should().Equal([(long?)1296269]);
    }

    [Fact]
    public async Task ATokenByRepositoryId_AsksForThatId_AndChecksGitHubAnsweredForIt_WhateverItIsCalledNow()
    {
        var (tokens, handler, _) = Tokens(respond: _ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            // Renamed since the list was made: the ID is the same repository.
            Content = new StringContent(TokenAnswer(fullName: "acme/gadgets"), Encoding.UTF8, "application/json")
        });

        (await tokens.ForRepositoryAsync(42, "acme", "widgets", 1, default)).Should().Be("ghs_minted");

        using var body = JsonDocument.Parse(handler.RequestBodies[0]);
        body.RootElement.GetProperty("repository_ids").EnumerateArray().Select(r => r.GetInt64()).Should().Equal(1);
        body.RootElement.TryGetProperty("repositories", out _).Should().BeFalse();
        await tokens.Invoking(t => t.ForRepositoryAsync(42, "acme", "widgets", 2, default)).Should().ThrowAsync<CredentialRejectedException>()
            .WithMessage("*doesn't include acme/widgets*", "GitHub answered for another repository");
    }

    [Theory]
    [InlineData("""{"accountLogin":"acme","repositories":["acme/handbook"],"listedBy":"mallory"}""",
        "Reconnect GitHub: acme/widgets isn't among the repositories mallory could read through the GitHub App when connecting it; connecting GitHub again refreshes the list.")]
    [InlineData("""{"accountLogin":"acme","repositorySelection":"all"}""",
        "Reconnect GitHub: this GitHub App connection doesn't record which repositories it may read; connect GitHub again to record them.")]
    public async Task AnAppCredential_MintsNothingForARepositoryOutsideItsList_AndStaysActive(string metadata, string message)
    {
        // An organization's installation covers acme/widgets, but the person who connected it reads only acme/handbook.
        var handler = Readme();
        var tokens = new FakeGitHubAppTokens();
        var credentials = new FakeCredentialAccess().With(Widgets.ProjectId, ConnectorType.GitHub, null, CredentialKind.GitHubApp,
            accountId: "42", metadata: metadata);

        var act = () => TestGitHub.Connector(handler, credentials, tokens).FetchAsync(Widgets, null, default);

        (await act.Should().ThrowAsync<CredentialRejectedException>()).WithMessage(message);
        tokens.Calls.Should().BeEmpty("no token is minted for it");
        handler.Requests.Should().BeEmpty();
        credentials.Refused.Should().BeEmpty("only this source's check fails; the connection stays Active");
    }

    [Fact]
    public async Task CreatingOrMovingASource_ToARepositoryOutsideTheList_IsRefused_ButItsOwnTokenOrNoAppIsNotChecked()
    {
        var credentials = new FakeCredentialAccess().With(Widgets.ProjectId, ConnectorType.GitHub, null, CredentialKind.GitHubApp,
            accountId: "42", metadata: Listed);
        var connector = TestGitHub.Connector(credentials: credentials);

        await connector.ValidateAccessAsync(Widgets.ProjectId, """{"owner":"ACME","repo":"Widgets"}""", default);
        (await connector.Invoking(c => c.ValidateAccessAsync(Widgets.ProjectId, """{"owner":"acme","repo":"secrets"}""", default))
            .Should().ThrowAsync<CredentialRejectedException>()).WithMessage("*acme/secrets isn't among the repositories octocat could read*");
        await connector.ValidateAccessAsync(Widgets.ProjectId, """{"owner":"acme","repo":"secrets","token":"github_pat_own"}""", default);
        await connector.ValidateAccessAsync(Guid.NewGuid(), """{"owner":"acme","repo":"secrets"}""", default);
    }

    [Fact]
    public async Task TheSetupCheck_ReadsThePersonsLogin_FindsTheInstallation_AndListsOnlyTheRepositoriesTheyCanRead()
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.PathAndQuery switch
        {
            "/login/oauth/access_token" => Json("""{"access_token":"ghu_person","token_type":"bearer"}"""),
            "/user" => Json("""{"login":"mallory","id":7}"""),
            "/user/installations?per_page=100&page=1" => Json("""
                {"total_count":2,"installations":[
                  {"id":7,"account":{"login":"mallory","type":"User"},"repository_selection":"all"},
                  {"id":42,"account":{"login":"acme","type":"Organization"},"repository_selection":"all"}]}
                """),
            "/user/installations/42/repositories?per_page=100&page=1" => Json(
                "{\"total_count\":101,\"repositories\":[" + string.Join(',', Enumerable.Range(0, 100).Select(i => $"{{\"id\":{1000 + i},\"full_name\":\"Acme/Repo{i}\"}}")) + "]}"),
            "/user/installations/42/repositories?per_page=100&page=2" => Json("""{"total_count":101,"repositories":[{"full_name":"acme/handbook"}]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var http = TestOutbound.On(handler);
        var installations = new GitHubInstallations(http, Options.Create(App()));

        var found = await installations.FindUsersInstallationAsync("the-code", 42, default);

        found.Should().NotBeNull();
        (found!.Id, found.AccountLogin, found.AccountType, found.UserLogin).Should().Be((42L, "acme", "Organization", "mallory"));
        found.Repositories.Should().HaveCount(101).And.Contain("acme/repo0").And.Contain("acme/handbook");
        found.RepositoryIds.Should().HaveCount(100, "a repository listed without an ID is kept by name only");
        found.RepositoryIds!["acme/repo0"].Should().Be(1000);
        handler.RequestBodies[0].Should().Contain("client_secret=app-client-secret").And.Contain("code=the-code");
        handler.Requests.Skip(1).Should().OnlyContain(r => r.Headers.Authorization!.ToString() == "Bearer ghu_person");

        (await installations.FindUsersInstallationAsync("the-code", 99, default)).Should().BeNull("installation 99 isn't the person's");
        handler.Requests.Should().NotContain(r => r.RequestUri!.AbsolutePath == "/user/installations/99/repositories");
    }

    [Fact]
    public async Task ATokenInTheSettings_WinsOverTheProjectsCredential()
    {
        var handler = Readme();
        var tokens = new FakeGitHubAppTokens();
        var credentials = new FakeCredentialAccess().With(Widgets.ProjectId, ConnectorType.GitHub, null, CredentialKind.GitHubApp, accountId: "42", metadata: Listed);
        var own = new Source(Widgets.ProjectId, ConnectorType.GitHub, "Widgets", """{"owner":"acme","repo":"widgets","token":"github_pat_own"}""").Sealed();

        (await TestGitHub.Connector(handler, credentials, tokens).FetchAsync(own, null, default)).Openly.Should().BeFalse();

        handler.Requests.Should().OnlyContain(r => r.Headers.Authorization!.ToString() == "Bearer github_pat_own");
        tokens.Calls.Should().BeEmpty();
        credentials.Gets.Should().Be(0);
    }

    [Fact]
    public void TheCatalogEntry_ListsTheApp_AndItsHook_OnlyWhileTheAppIsSetUp()
    {
        var on = TestGitHub.Connector(options: App()).Describe();
        on.CredentialKinds.Should().Equal([CredentialKind.GitHubApp]);
        on.AppHook.Should().BeTrue();
        on.HookModes.Should().Equal([HookMode.GitHub]);

        var off = TestGitHub.Connector().Describe();
        off.CredentialKinds.Should().BeEmpty("a source's own token is a setting, not a credential");
        off.AppHook.Should().BeFalse();
        off.HookModes.Should().Equal([HookMode.GitHub], "a per-source hook needs no App");
        off.Available.Should().BeTrue();
    }

    [Fact]
    public async Task AnAppCredentialWithoutANumericInstallation_IsRejected()
    {
        var credentials = new FakeCredentialAccess().With(Widgets.ProjectId, ConnectorType.GitHub, null, CredentialKind.GitHubApp, accountId: "octocat");

        var act = () => TestGitHub.Connector(Readme(), credentials).FetchAsync(Widgets, null, default);

        await act.Should().ThrowAsync<CredentialRejectedException>();
    }

    [Fact]
    public async Task Requests_GoToTheConfiguredApi_WithTheProjectsToken()
    {
        var handler = Readme();
        var http = TestOutbound.On(handler);
        var credentials = new FakeCredentialAccess().With(Widgets.ProjectId, ConnectorType.GitHub, null, CredentialKind.GitHubApp, accountId: "42", metadata: Listed);
        var connector = new GitHubConnector(http, credentials, new FakeGitHubAppTokens(), TestCredentials.App(),
            Options.Create(new GitHubOptions { ApiBaseUrl = "https://ghe.example.org/api/v3/" }), NullLogger<GitHubConnector>.Instance);

        await connector.FetchAsync(Widgets, null, default);

        handler.Requests.Select(r => r.RequestUri!.ToString()).Should().Equal(
            "https://ghe.example.org/api/v3/repos/acme/widgets/commits/HEAD",
            "https://ghe.example.org/api/v3/repos/acme/widgets/contents/README.md");
        handler.Requests.Should().OnlyContain(r => r.Headers.Authorization!.ToString() == "Bearer ghs_app_42" && r.Headers.Contains("X-GitHub-Api-Version"));
    }

    /// <summary>
    /// The real token cache and the connector on one handler: GitHub mints <c>ghs_1</c>, <c>ghs_2</c>, … (or answers
    /// <paramref name="mint"/> from the second mint on), and refuses every token <paramref name="refused"/> picks.
    /// </summary>
    private static (GitHubConnector Connector, FakeHttpMessageHandler Handler, FakeCredentialAccess Credentials) AppConnector(
        Func<string, bool> refused, HttpStatusCode mint = HttpStatusCode.Created)
    {
        var minted = 0;
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/app/installations/42/access_tokens")
                return ++minted > 1 && mint != HttpStatusCode.Created
                    ? new HttpResponseMessage(mint) { Content = new StringContent("""{"message":"x"}""") }
                    : new HttpResponseMessage(HttpStatusCode.Created)
                    {
                        Content = new StringContent(TokenAnswer(token: $"ghs_{minted}"), Encoding.UTF8, "application/json")
                    };
            return refused(request.Headers.Authorization!.Parameter!) ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : ReadmeAnswer(request);
        });
        var http = TestOutbound.On(handler);
        var tokens = new GitHubAppTokens(http, Options.Create(App()), new ManualTimeProvider(Start), NullLogger<GitHubAppTokens>.Instance);
        var credentials = new FakeCredentialAccess().With(Widgets.ProjectId, ConnectorType.GitHub, null, CredentialKind.GitHubApp, accountId: "42", metadata: Listed);
        return (new GitHubConnector(http, credentials, tokens, TestCredentials.App(), Options.Create(App()), NullLogger<GitHubConnector>.Instance), handler, credentials);
    }

    private static IEnumerable<HttpRequestMessage> Mints(FakeHttpMessageHandler handler) =>
        handler.Requests.Where(r => r.Method == HttpMethod.Post);

    [Fact]
    public async Task A401ToACachedInstallationToken_DropsIt_AndMintsAnotherOnce_BeforeAnyRejection()
    {
        // GitHub revoked ghs_1 before it expired.
        var (connector, handler, credentials) = AppConnector(refused: token => token == "ghs_1");

        (await connector.FetchAsync(Widgets, null, default)).Text.Should().Be("# Readme");
        (await connector.FetchAsync(Widgets, null, default)).Text.Should().Be("# Readme");

        Mints(handler).Should().HaveCount(2, "one renewal, then the new token is cached");
        handler.Requests.Where(r => r.Method == HttpMethod.Get).Select(r => r.Headers.Authorization!.Parameter)
            .Should().Equal("ghs_1", "ghs_2", "ghs_2", "ghs_2", "ghs_2");
        credentials.Refused.Should().BeEmpty();
    }

    [Fact]
    public async Task A401ToTheNewTokenToo_FailsOnlyThisCheck_WithoutMintingAgain_OrMarkingTheConnection()
    {
        var (connector, handler, credentials) = AppConnector(refused: _ => true);

        var act = () => connector.FetchAsync(Widgets, null, default);

        (await act.Should().ThrowAsync<SourceReadException>())
            .WithMessage("GitHub refused the App's newly minted token (401); the next check tries again.");
        Mints(handler).Should().HaveCount(2);
        credentials.Refused.Should().BeEmpty("minting worked, so reconnecting would change nothing: the other sources keep reading");
    }

    [Fact]
    public async Task A401_WhenTheInstallationIsGone_FailsWithTheMintsReason_AsAnyMintWould()
    {
        var (connector, handler, credentials) = AppConnector(refused: _ => true, mint: HttpStatusCode.NotFound);

        var act = () => connector.FetchAsync(Widgets, null, default);

        (await act.Should().ThrowAsync<CredentialRejectedException>()).WithMessage("Reconnect GitHub: the GitHub App's installation is gone.");
        Mints(handler).Should().HaveCount(2);
        credentials.Refused.Should().BeEmpty("the App's installation events say when it's gone (C35.4)");
    }

    [Fact]
    public async Task GitHubsRateLimits_MakeTheCheckBusy()
    {
        var reset = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var exhausted = new FakeHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.Add("x-ratelimit-remaining", "0");
            response.Headers.Add("x-ratelimit-reset", reset.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return response;
        });
        var busy = await TestGitHub.Connector(exhausted).Invoking(c => c.FetchAsync(Widgets, null, default)).Should().ThrowAsync<SourceBusyException>();
        busy.Which.RetryAfter.Should().BeCloseTo(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10));
        busy.Which.Provider.Should().Be("GitHub");

        var forbidden = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        await TestGitHub.Connector(forbidden).Invoking(c => c.FetchAsync(Widgets, null, default)).Should().ThrowAsync<SourceReadException>(
            "a plain 403 is no rate limit");
    }

    // ---- Settings ----

    private static IReadOnlyList<string> Validate(GitHubOptions options, params string[] allowedHosts) =>
        new GitHubOptionsValidator(TestOutbound.Allow(allowedHosts)).Validate(null, options).Failures?.ToList() ?? [];

    [Fact]
    public void Settings_TheDefaultsAndAFullApp_AreValid()
    {
        Validate(new GitHubOptions()).Should().BeEmpty();
        Validate(App()).Should().BeEmpty();
        // Unset compose values arrive as empty strings: they count as unset.
        Validate(new GitHubOptions { App = new GitHubAppOptions { AppId = "", Slug = "", ClientId = "", ClientSecret = "", PrivateKey = "", WebhookSecret = "" } })
            .Should().BeEmpty();
    }

    [Fact]
    public void Settings_APartialApp_IsRefused()
    {
        var partial = App();
        partial.App.WebhookSecret = "";

        Validate(partial).Should().ContainSingle().Which.Should().Contain("all six");
    }

    [Theory]
    [InlineData("not a key")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nAAAA\n-----END RSA PRIVATE KEY-----")]
    public void Settings_AKeyThatIsntAnRsaPrivateKey_IsRefused_WithoutQuotingIt(string pem)
    {
        var bad = App();
        bad.App.PrivateKey = pem;

        var failure = Validate(bad).Should().ContainSingle().Subject;
        failure.Should().Contain("GitHub:App:PrivateKey").And.NotContain(pem);
    }

    [Fact]
    public void Settings_APublicKey_IsRefused_AndEscapedLineBreaksAreRead()
    {
        var publicOnly = App();
        publicOnly.App.PrivateKey = Key.ExportRSAPublicKeyPem();
        Validate(publicOnly).Should().ContainSingle().Which.Should().Contain("PrivateKey");

        var escaped = App();
        escaped.App.PrivateKey = Pem.Replace("\n", "\\n");
        Validate(escaped).Should().BeEmpty("environment variables often carry \\n for line breaks");
    }

    [Fact]
    public void Settings_TheAppIdAndSlug_AreChecked()
    {
        var app = App();
        app.App.AppId = "abc";
        app.App.Slug = "Not A Slug";

        Validate(app).Should().HaveCount(2);
    }

    [Fact]
    public void Settings_BaseUrls_FollowTheOutboundRules()
    {
        Validate(new GitHubOptions { ApiBaseUrl = "http://ghe.internal/api/v3" }).Should().ContainSingle().Which.Should().Contain("GitHub:ApiBaseUrl");
        Validate(new GitHubOptions { ApiBaseUrl = "http://connector-stub:8080/github/api", OAuthBaseUrl = "http://connector-stub:8080/github/web" },
            "connector-stub").Should().BeEmpty("an allowlisted host may use http");
        Validate(new GitHubOptions { WebBaseUrl = "http://localhost:17886/github/web" }).Should().BeEmpty("the browser opens it, on this machine");
        Validate(new GitHubOptions { WebBaseUrl = "http://github.example.org" }).Should().ContainSingle().Which.Should().Contain("GitHub:WebBaseUrl");
        Validate(new GitHubOptions { OAuthBaseUrl = "not a url" }).Should().ContainSingle().Which.Should().Contain("GitHub:OAuthBaseUrl");
    }

    private static byte[] Base64Url(string text)
    {
        var base64 = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
    }
}
