using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Web;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Notion;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors.Notion;

/// <summary>
/// Notion's sign-in (CONTRACTS C37.1): a pasted internal integration token checked with <c>users/me</c>, the optional
/// OAuth client (JSON token calls with HTTP Basic), and the <c>Sources:Notion</c> settings.
/// </summary>
public class NotionSignInTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static readonly NotionOptions Client = new() { ClientId = "client-1", ClientSecret = "secret-1" };

    [Fact]
    public async Task APastedToken_IsCheckedWithUsersMe_AndDescribesTheWorkspace_NeverAPerson()
    {
        var notion = new FakeNotion();
        notion.Me["bot"]!["owner"] = JsonSerializer.SerializeToNode(new
        {
            type = "user", user = new { @object = "user", id = "u-1", type = "person", name = "Ada", person = new { email = "ada@example.org" } }
        });

        var account = await new NotionTokenCredentialChecker(notion.ApiWith()).CheckAsync(FakeNotion.Token, TestCredentials.Json(), default);

        account.Id.Should().Be("e1e5a2c4-9f6b-4d3a-8a51-3c7f0b2d9e10");
        account.Name.Should().Be("Notion (Acme)");
        account.Details.Should().Be("""{"workspaceName":"Acme"}""");
        (account.Name + account.Details).Should().NotContain("ada@example.org").And.NotContain("Ada");
        notion.Paths.Should().Equal("/v1/users/me");
        notion.Pacer.Keys.Should().ContainSingle().Which.Should().StartWith("token:").And.NotContain(FakeNotion.Token);
    }

    [Fact]
    public async Task AWorkspaceWithoutAName_IsJustNotion()
    {
        var notion = new FakeNotion();
        notion.Me["bot"]!["workspace_name"] = null;

        var account = await new NotionTokenCredentialChecker(notion.ApiWith()).CheckAsync(FakeNotion.Token, TestCredentials.Json(), default);

        (account.Name, account.Details).Should().Be(("Notion", null));
    }

    [Fact]
    public async Task ARefusedToken_IsCredentialRejected_WithoutTheToken()
    {
        var checker = new NotionTokenCredentialChecker(new FakeNotion().ApiWith());

        var act = () => checker.CheckAsync("ntn_wrong-token", TestCredentials.Json(), default);

        var rejected = (await act.Should().ThrowAsync<CredentialRejectedException>()).Which;
        rejected.Message.Should().Be("Reconnect Notion: Notion didn't accept the token.");
        rejected.Message.Should().NotContain("ntn_wrong-token");
    }

    [Fact]
    public async Task AUserWithoutAWorkspace_IsRejected_AndARateLimitSaysToTryAgain()
    {
        var notion = new FakeNotion();
        notion.Me["bot"] = new System.Text.Json.Nodes.JsonObject();
        var checker = new NotionTokenCredentialChecker(notion.ApiWith());
        (await checker.Invoking(c => c.CheckAsync(FakeNotion.Token, TestCredentials.Json(), default))
            .Should().ThrowAsync<CredentialRejectedException>()).Which.Reason.Should().Be("Notion's answer doesn't describe an integration's workspace");

        notion.Fail("/users/me", HttpStatusCode.TooManyRequests, "error-429.json");
        (await checker.Invoking(c => c.CheckAsync(FakeNotion.Token, TestCredentials.Json(), default))
            .Should().ThrowAsync<SourceReadException>()).Which.Message.Should().Be("Notion is rate-limiting requests. Try again in a minute.");
    }

    [Fact]
    public void TheAuthorizeUrl_AsksForTheUsersOwnPages_WithoutPkce()
    {
        var provider = Provider(_ => Json("{}"));

        var url = new Uri(provider.SignInUrl("https://arxtic.example.org/api/connectors/notion/callback", new SignInTicket("the-state", "verifier")));

        (provider.Configured, provider.Id).Should().Be((true, "notion"));
        url.GetLeftPart(UriPartial.Path).Should().Be("https://api.notion.com/v1/oauth/authorize");
        var query = HttpUtility.ParseQueryString(url.Query);
        (query["client_id"], query["owner"], query["state"]).Should().Be(("client-1", "user", "the-state"));
        query["code_challenge"].Should().BeNull();
    }

    [Fact]
    public async Task TheExchange_IsAJsonPost_WithBasicClientAuthentication_AndKeepsTheRefreshToken()
    {
        var handler = new FakeHttpMessageHandler(_ => Json(FakeNotion.Fixture("token.json").ToJsonString()));

        var tokens = await Provider(handler).ExchangeAsync("the-code", "https://arxtic.example.org/cb", "ignored-verifier", default);

        tokens.Should().Be(new OAuthTokens("stub-notion-access-fixture", "stub-notion-refresh-fixture"));
        var request = handler.Requests.Should().ContainSingle().Subject;
        (request.Method, request.RequestUri!.ToString()).Should().Be((HttpMethod.Post, "https://api.notion.com/v1/oauth/token"));
        Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)).Should().Be("client-1:secret-1");
        request.Headers.GetValues("Notion-Version").Should().Equal(NotionOptions.DefaultVersion);
        request.Content!.Headers.ContentType!.MediaType.Should().Be("application/json");
        handler.RequestBodies[0].Should().Be("""{"grant_type":"authorization_code","code":"the-code","redirect_uri":"https://arxtic.example.org/cb"}""");
    }

    [Fact]
    public async Task GivingAccessBack_PostsTheAccessTokenAsJson()
    {
        var handler = new FakeHttpMessageHandler(_ => Json("{}"));

        await Provider(handler).RevokeAsync(new OAuthTokens("the-token", "the-refresh-token"), default);

        handler.Requests.Should().ContainSingle("Notion's reference revokes an access token, never a refresh token")
            .Which.RequestUri!.ToString().Should().Be("https://api.notion.com/v1/oauth/revoke");
        handler.RequestBodies[0].Should().Be("""{"token":"the-token"}""");
    }

    [Fact]
    public async Task TheNewTokensAccount_IsItsWorkspace()
    {
        var notion = new FakeNotion();
        notion.ValidTokens.Add("oauth-access");
        var provider = new NotionOAuthProvider(TestOutbound.On(new FakeHttpMessageHandler(_ => Json("{}"))), new ManualTimeProvider(Now),
            notion.ApiWith(Client), Options.Create(Client));

        var account = await provider.DescribeAsync(new OAuthTokens("oauth-access"), default);

        (account.Id, account.Name).Should().Be(("e1e5a2c4-9f6b-4d3a-8a51-3c7f0b2d9e10", "Notion (Acme)"));
        await provider.Invoking(p => p.DescribeAsync(new OAuthTokens("refused"), default)).Should().ThrowAsync<Exception>();
    }

    [Fact]
    public void WithoutItsClient_OAuthIsOff()
    {
        new NotionOAuthProvider(TestOutbound.On(new FakeHttpMessageHandler(_ => Json("{}"))), new ManualTimeProvider(Now), new FakeNotion().ApiWith(),
            Options.Create(new NotionOptions { ClientId = "", ClientSecret = "" })).Configured.Should().BeFalse();
    }

    // ---- Settings ----

    [Fact]
    public void TheDefaults_NeedNothing()
    {
        var options = new NotionOptions { ApiBaseUrl = "", AuthorizeUrl = " ", Version = "" };

        Validate(options).Should().BeEmpty();
        (options.Api, options.Authorize, options.ApiVersion, options.Configured)
            .Should().Be(("https://api.notion.com", "https://api.notion.com/v1/oauth/authorize", "2026-12-01", false));
    }

    [Theory]
    [InlineData("client", null, null, null, null, "Sources:Notion:ClientId and Sources:Notion:ClientSecret must be set together, or neither.")]
    [InlineData(null, null, "http://api.example.org", null, null, "Sources:Notion:ApiBaseUrl must use https.")]
    [InlineData(null, null, null, "http://notion.example.org/authorize", null, "Sources:Notion:AuthorizeUrl must use https.")]
    [InlineData(null, null, null, null, "latest", "Sources:Notion:Version must be a Notion API version such as 2026-12-01.")]
    public void BadSettings_StopStartup(string? clientId, string? secret, string? api, string? authorize, string? version, string error)
    {
        Validate(new NotionOptions { ClientId = clientId, ClientSecret = secret, ApiBaseUrl = api, AuthorizeUrl = authorize, Version = version })
            .Should().Equal(error);
    }

    [Fact]
    public void TheStubsUrls_AreAllowed_ForAListedHost()
    {
        Validate(new NotionOptions
        {
            ApiBaseUrl = "http://connector-stub:8080/notion",
            AuthorizeUrl = "http://localhost:17886/notion/v1/oauth/authorize"
        }, "connector-stub").Should().BeEmpty();
    }

    private static IEnumerable<string> Validate(NotionOptions options, params string[] allowedHosts) =>
        new NotionOptionsValidator(TestOutbound.Allow(allowedHosts)).Validate(null, options).Failures ?? [];

    private static NotionOAuthProvider Provider(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        Provider(new FakeHttpMessageHandler(respond));

    private static NotionOAuthProvider Provider(FakeHttpMessageHandler handler) =>
        new(TestOutbound.On(handler), new ManualTimeProvider(Now), new FakeNotion().ApiWith(Client), Options.Create(Client));

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
