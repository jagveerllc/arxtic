using System.Net;
using System.Text.Json;
using System.Web;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Infrastructure.Connectors.Linear;
using Arxtic.Tests.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors.Linear;

/// <summary>
/// Signing Linear in (CONTRACTS C39.2, C33.3): a pasted API key checked with the viewer query, the optional OAuth
/// client (PKCE, the <c>read</c> scope, Linear's two shapes of <c>scope</c>, revocation), and the startup checks of
/// <c>Sources:Linear</c>.
/// </summary>
public class LinearSignInTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 6, 12, 0, 0, TimeSpan.Zero);

    private static FakeHttpMessageHandler Viewer() =>
        IssueFixtures.Handler(_ => IssueFixtures.Answer(IssueFixtures.Read("linear", "viewer.json")));

    [Fact]
    public async Task AnApiKey_IsCheckedWithTheViewerQuery_AndTheAccountIsTheOrganization()
    {
        var handler = Viewer();

        var account = await new LinearTokenCredentialChecker(LinearConnectorTests.Api(handler))
            .CheckAsync("lin_api_key1", TestCredentials.Json(), default);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.RequestUri!.ToString().Should().Be("https://api.linear.app/graphql");
        request.Headers.GetValues("Authorization").Should().Equal("lin_api_key1");
        var body = JsonDocument.Parse(handler.RequestBodies[0]).RootElement;
        body.GetProperty("query").GetString().Should().Be("query ArxticViewer { viewer { id organization { id name } } }");
        body.GetProperty("operationName").GetString().Should().Be("ArxticViewer");
        account.Id.Should().Be("dc844923-f9a4-40a3-825c-dea7747e57d6");
        account.Name.Should().Be("Linear (Acme)");
        account.Details.Should().Be("""{"organization":"Acme"}""");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task ARefusedKey_IsCredentialRejected(HttpStatusCode status)
    {
        var handler = IssueFixtures.Handler(_ => IssueFixtures.Answer(IssueFixtures.Read("linear", "error-authentication.json"), status));

        var act = () => new LinearTokenCredentialChecker(LinearConnectorTests.Api(handler)).CheckAsync("lin_api_wrong", TestCredentials.Json(), default);

        var rejected = (await act.Should().ThrowAsync<CredentialRejectedException>()).Which;
        rejected.Message.Should().Be("Reconnect Linear: Linear didn't accept the API key.");
        rejected.Message.Should().NotContain("lin_api_wrong");
    }

    [Fact]
    public async Task AViewerWithoutAnOrganization_IsRefused()
    {
        var handler = IssueFixtures.Handler(_ => IssueFixtures.Answer("""{"data":{"viewer":{"id":"u1"}}}"""));

        var act = () => new LinearTokenCredentialChecker(LinearConnectorTests.Api(handler)).CheckAsync("lin_api_key1", TestCredentials.Json(), default);

        await act.Should().ThrowAsync<SourceReadException>().WithMessage("Linear's answer has no organization for this account.");
    }

    private static LinearOAuthProvider OAuth(FakeHttpMessageHandler handler, LinearOptions? options = null)
    {
        options ??= new LinearOptions { ClientId = "client-1", ClientSecret = "secret-1" };
        return new LinearOAuthProvider(TestOutbound.On(handler), new ManualTimeProvider(Now), LinearConnectorTests.Api(handler, options),
            Options.Create(options));
    }

    [Fact]
    public void OAuth_IsConfiguredOnlyWithBothTheClientIdAndSecret()
    {
        OAuth(Viewer()).Configured.Should().BeTrue();
        OAuth(Viewer(), new LinearOptions()).Configured.Should().BeFalse();
        OAuth(Viewer(), new LinearOptions { ClientId = "client-1", ClientSecret = " " }).Configured.Should().BeFalse();
        OAuth(Viewer()).Id.Should().Be("linear");
    }

    [Fact]
    public void TheAuthorizeUrl_AsksForRead_WithPkce()
    {
        var url = new Uri(OAuth(Viewer()).SignInUrl("https://arxtic.example.org/api/connectors/linear/callback",
            new SignInTicket("the-state", "verifier")));

        url.GetLeftPart(UriPartial.Path).Should().Be("https://linear.app/oauth/authorize");
        var query = HttpUtility.ParseQueryString(url.Query);
        (query["client_id"], query["scope"], query["state"], query["code_challenge_method"]).Should().Be(("client-1", "read", "the-state", "S256"));
    }

    [Theory]
    [InlineData("\"read write\"", "read write")]
    [InlineData("[\"read\",\"write\"]", "read write")]
    public async Task TheExchange_ReadsLinearsScope_AsAStringOrAList(string scope, string expected)
    {
        var handler = IssueFixtures.Handler(_ => IssueFixtures.Answer(
            $$"""{"access_token":"oauth-access-1","token_type":"Bearer","expires_in":86399,"scope":{{scope}},"refresh_token":"refresh-1"}"""));

        var tokens = await OAuth(handler).ExchangeAsync("code-1", "https://arxtic.example.org/api/connectors/linear/callback", "verifier", default);

        tokens.Should().Be(new OAuthTokens("oauth-access-1", "refresh-1", Now.AddSeconds(86399), expected));
        handler.Requests[0].RequestUri!.ToString().Should().Be("https://api.linear.app/oauth/token");
        HttpUtility.ParseQueryString(handler.RequestBodies[0])["code_verifier"].Should().Be("verifier");
    }

    [Fact]
    public async Task Describe_ReadsTheOrganization_WithTheBearerToken()
    {
        var handler = Viewer();

        var account = await OAuth(handler).DescribeAsync(new OAuthTokens("oauth-access-1"), default);

        handler.Requests[0].Headers.Authorization!.ToString().Should().Be("Bearer oauth-access-1");
        account.Name.Should().Be("Linear (Acme)");
    }

    [Fact]
    public async Task GivingAccessBack_PostsEachToken()
    {
        var handler = IssueFixtures.Handler(_ => IssueFixtures.Answer("{}"));

        await OAuth(handler, new LinearOptions { ClientId = "client-1", ClientSecret = "secret-1", ApiBaseUrl = "http://connector-stub:8080/linear" })
            .RevokeAsync(new OAuthTokens("access-1", "refresh-1"), default);

        handler.Requests.Select(r => r.RequestUri!.ToString()).Should().Equal(
            "http://connector-stub:8080/linear/oauth/revoke", "http://connector-stub:8080/linear/oauth/revoke");
        handler.RequestBodies.Select(b => HttpUtility.ParseQueryString(b)["token"]).Should().Equal(["refresh-1", "access-1"],
            "Linear doesn't say whether revoking one ends the other");
    }

    // ---- Sources:Linear ----

    private static ValidateOptionsResult Validate(LinearOptions options, params string[] allowedHosts) =>
        new LinearOptionsValidator(TestOutbound.Allow(allowedHosts))
            .Validate(null, options);

    [Fact]
    public void Options_Unset_AreValid_AndUseLinearsAddresses()
    {
        var options = new LinearOptions { ClientId = "", ClientSecret = "", ApiBaseUrl = "", AuthorizeUrl = " " };

        Validate(options).Succeeded.Should().BeTrue();
        options.Configured.Should().BeFalse();
        options.GraphQl.Should().Be("https://api.linear.app/graphql");
        options.Authorize.Should().Be("https://linear.app/oauth/authorize");
    }

    [Theory]
    [InlineData("client-1", null, "must be set together")]
    [InlineData(null, "secret-1", "must be set together")]
    public void Options_TheClientIdAndSecret_GoTogether(string? id, string? secret, string error) =>
        Validate(new LinearOptions { ClientId = id, ClientSecret = secret }).FailureMessage.Should().Contain(error);

    [Fact]
    public void Options_TheApiUrl_FollowsTheOutboundRules_AndTheAuthorizeUrlTheBrowsersRules()
    {
        Validate(new LinearOptions { ApiBaseUrl = "http://connector-stub:8080/linear" }).Succeeded.Should().BeFalse();
        Validate(new LinearOptions { ApiBaseUrl = "http://connector-stub:8080/linear" }, "connector-stub").Succeeded.Should().BeTrue();
        Validate(new LinearOptions { AuthorizeUrl = "http://localhost:17886/linear/oauth/authorize" }).Succeeded.Should().BeTrue();
        Validate(new LinearOptions { AuthorizeUrl = "http://linear.example.org/oauth/authorize" }).Succeeded.Should().BeFalse();
        Validate(new LinearOptions { AuthorizeUrl = "javascript:alert(1)" }).Succeeded.Should().BeFalse();
    }
}
