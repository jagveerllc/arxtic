using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Infrastructure.Connectors.Slack;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors.Slack;

/// <summary>
/// Slack's sign-in (CONTRACTS C38.1): a pasted bot token checked with <c>auth.test</c>, "Add to Slack" (OAuth v2 with
/// HTTP Basic, Slack's <c>ok: false</c> refusals, bot tokens only), revocation that never breaks another project or
/// someone's own app, and the <c>Sources:Slack</c> settings.
/// </summary>
public class SlackSignInTests
{
    private static readonly SlackOptions Client = new() { ClientId = "client-1", ClientSecret = "secret-1" };

    [Fact]
    public async Task APastedBotToken_IsCheckedWithAuthTest_AndDescribesTheTeam()
    {
        var slack = new FakeSlack();

        var account = await new SlackTokenCredentialChecker(slack.ApiWith()).CheckAsync(FakeSlack.Token, TestCredentials.Json(), default);

        (account.Id, account.Name).Should().Be((FakeSlack.Team, "Slack (Acme)"));
        account.Details.Should().Be("""{"teamDomain":"acme-stub","botUserId":"U0BOT00001"}""");
        slack.Methods.Should().Equal("auth.test");
        slack.Requests[0].Headers.Authorization!.ToString().Should().Be($"Bearer {FakeSlack.Token}");
    }

    [Theory]
    [InlineData("xoxp-a-user-token", "Reconnect Slack: this is a user token; paste the app's bot token (xoxb-).")]
    [InlineData("xapp-an-app-token", "Reconnect Slack: a Slack bot token starts with xoxb-.")]
    public async Task OtherKindsOfToken_AreRefused_BeforeAnythingIsSent(string token, string message)
    {
        var slack = new FakeSlack();

        var act = () => new SlackTokenCredentialChecker(slack.ApiWith()).CheckAsync(token, TestCredentials.Json(), default);

        (await act.Should().ThrowAsync<CredentialRejectedException>()).Which.Message.Should().Be(message);
        slack.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ARefusedToken_OrOneWithoutABot_IsRejected_WithoutTheToken()
    {
        var slack = new FakeSlack();
        var checker = new SlackTokenCredentialChecker(slack.ApiWith());

        var refused = await checker.Invoking(c => c.CheckAsync("xoxb-wrong", TestCredentials.Json(), default)).Should().ThrowAsync<CredentialRejectedException>();
        refused.Which.Message.Should().Be("Reconnect Slack: Slack didn't accept the token (invalid_auth).").And.NotContain("xoxb-wrong");

        slack.Auth.Remove("bot_id");
        (await checker.Invoking(c => c.CheckAsync(FakeSlack.Token, TestCredentials.Json(), default)).Should().ThrowAsync<CredentialRejectedException>())
            .Which.Reason.Should().Be("this is a user token; paste the app's bot token (xoxb-)");

        slack.Fail("auth.test", () => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":false,"error":"no_permission"}""", System.Text.Encoding.UTF8, "application/json")
        });
        (await checker.Invoking(c => c.CheckAsync(FakeSlack.Token, TestCredentials.Json(), default)).Should().ThrowAsync<CredentialRejectedException>())
            .Which.Message.Should().Be("Reconnect Slack: Slack didn't accept the token (no_permission).", "a pasted token is still refused at the field");

        slack.Fail("auth.test", () => FakeSlack.RateLimited(5));
        (await checker.Invoking(c => c.CheckAsync(FakeSlack.Token, TestCredentials.Json(), default)).Should().ThrowAsync<SourceReadException>())
            .Which.Message.Should().Be("Slack is rate-limiting requests. Try again in a minute.");
    }

    [Fact]
    public void TheTeamDomain_ComesFromSlacksUrlOnly()
    {
        SlackApi.TeamDomain("https://acme-stub.slack.com/").Should().Be("acme-stub");
        SlackApi.TeamDomain("https://evil.example.org/").Should().BeNull();
        SlackApi.TeamDomain("http://acme.slack.com/").Should().BeNull();
        SlackApi.TeamDomain(null).Should().BeNull();
    }

    [Fact]
    public void TheInstallUrl_AsksForTheBotScopes_WithoutPkce()
    {
        var provider = Provider(new FakeSlack());

        var url = new Uri(provider.SignInUrl("https://arxtic.example.org/api/connectors/slack/callback", new SignInTicket("the-state", "verifier")));

        (provider.Configured, provider.Id).Should().Be((true, "slack"));
        url.GetLeftPart(UriPartial.Path).Should().Be("https://slack.com/oauth/v2/authorize");
        var query = HttpUtility.ParseQueryString(url.Query);
        (query["client_id"], query["scope"], query["state"])
            .Should().Be(("client-1", "channels:history,channels:read,groups:history,groups:read,users:read", "the-state"));
        query["code_challenge"].Should().BeNull();
    }

    [Fact]
    public async Task TheExchange_UsesBasic_AndKeepsTheBotToken_WithItsScopesSpaceSeparated()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeSlack.Json(FakeSlack.Fixture("oauth-v2-access.json").ToJsonString()));

        var tokens = await Provider(new FakeSlack(), handler).ExchangeAsync("the-code", "https://arxtic.example.org/cb", "verifier", default);

        tokens.Should().Be(new OAuthTokens("xoxb-stub-oauth-fixture", "xoxe-1-stub-refresh-fixture", FakeSlack.Now.AddSeconds(43200),
            "channels:history channels:read groups:history groups:read users:read"));
        var request = handler.Requests.Single();
        request.RequestUri!.ToString().Should().Be("https://slack.com/api/oauth.v2.access");
        Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)).Should().Be("client-1:secret-1");
        var form = HttpUtility.ParseQueryString(handler.RequestBodies[0]);
        (form["code"], form["client_secret"], form["code_verifier"]).Should().Be(("the-code", null, null));
    }

    [Fact]
    public async Task AUserToken_IsRefused()
    {
        var provider = Provider(new FakeSlack(), new FakeHttpMessageHandler(_ => FakeSlack.Json("""{"ok":true,"access_token":"xoxp-user","token_type":"user"}""")));

        (await provider.Invoking(p => p.ExchangeAsync("c", "https://arxtic.example.org/cb", "verifier", default)).Should().ThrowAsync<OAuthRefusedException>())
            .Which.Message.Should().Be("Slack gave no bot token: install the app with its bot scopes.");
    }

    [Theory]
    [InlineData("invalid_refresh_token", true)]
    [InlineData("token_revoked", true)]
    [InlineData("internal_error", false)]
    public async Task ARefusedRefresh_MeansConnectingAgain_WhenSlackSaysTheTokenIsGone(string error, bool ended)
    {
        var provider = Provider(new FakeSlack(), new FakeHttpMessageHandler(_ => FakeSlack.Json($$"""{"ok":false,"error":"{{error}}"}""")));

        (await provider.Invoking(p => p.RefreshAsync("xoxe-1-old", default)).Should().ThrowAsync<OAuthRefusedException>())
            .Which.Ended.Should().Be(ended);
    }

    [Fact]
    public async Task GivingAccessBack_TakesTheBotsAccessToken_AndGetsANewOneFirst_WhenTokensRotate()
    {
        var slack = new FakeSlack();
        await Provider(slack).RevokeAsync(new OAuthTokens(FakeSlack.Token), default);
        slack.Methods.Should().Equal("auth.revoke");
        slack.Requests[0].Headers.Authorization!.ToString().Should().Be($"Bearer {FakeSlack.Token}");
        slack.ValidTokens.Should().BeEmpty();

        // Slack takes an xoxe- refresh token only at oauth.v2.access, never as a bearer, and the stored access token is hours old.
        var rotating = new FakeSlack();
        var token = new FakeHttpMessageHandler(_ => FakeSlack.Json($$"""{"ok":true,"access_token":"{{FakeSlack.Token}}","token_type":"bot"}"""));
        await Provider(rotating, token).RevokeAsync(new OAuthTokens("xoxb-expired", "xoxe-1-refresh"), default);
        HttpUtility.ParseQueryString(token.RequestBodies.Single())["refresh_token"].Should().Be("xoxe-1-refresh");
        rotating.Requests.Single().Headers.Authorization!.ToString().Should().Be($"Bearer {FakeSlack.Token}");
    }

    [Fact]
    public async Task TheNewTokensAccount_IsItsTeam()
    {
        var provider = Provider(new FakeSlack());

        (await provider.DescribeAsync(new OAuthTokens(FakeSlack.Token), default)).Id.Should().Be(FakeSlack.Team);
        await provider.Invoking(p => p.DescribeAsync(new OAuthTokens("xoxb-refused"), default)).Should().ThrowAsync<Exception>();
    }

    // ---- Settings ----

    [Fact]
    public void TheDefaults_NeedNothing()
    {
        var options = new SlackOptions { ApiBaseUrl = "", AuthorizeUrl = " ", SigningSecret = "" };

        Validate(options).Should().BeEmpty();
        (options.Api, options.Authorize, options.Configured, options.HookConfigured)
            .Should().Be(("https://slack.com/api", "https://slack.com/oauth/v2/authorize", false, false));
    }

    [Theory]
    [InlineData(null, "secret", null, null, "Sources:Slack:ClientId and Sources:Slack:ClientSecret must be set together, or neither.")]
    [InlineData(null, null, "http://slack.example.org/api", null, "Sources:Slack:ApiBaseUrl must use https.")]
    [InlineData(null, null, null, "ftp://slack.example.org", "Sources:Slack:AuthorizeUrl must be an absolute https URL.")]
    public void BadSettings_StopStartup(string? clientId, string? secret, string? api, string? authorize, string error)
    {
        Validate(new SlackOptions { ClientId = clientId, ClientSecret = secret, ApiBaseUrl = api, AuthorizeUrl = authorize }).Should().Equal(error);
    }

    [Fact]
    public void TheStubsUrls_AreAllowed_ForAListedHost()
    {
        Validate(new SlackOptions { ApiBaseUrl = "http://connector-stub:8080/slack/api", AuthorizeUrl = "http://localhost:17886/slack/oauth/v2/authorize" },
            "connector-stub").Should().BeEmpty();
    }

    private static IEnumerable<string> Validate(SlackOptions options, params string[] allowedHosts) =>
        new SlackOptionsValidator(TestOutbound.Allow(allowedHosts)).Validate(null, options).Failures ?? [];

    private static SlackOAuthProvider Provider(FakeSlack slack, FakeHttpMessageHandler? token = null) =>
        new(TestOutbound.On(() => token ?? slack.Handler), slack.Time, slack.ApiWith(Client), Options.Create(Client));
}
