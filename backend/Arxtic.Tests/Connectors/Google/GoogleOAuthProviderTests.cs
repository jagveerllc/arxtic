using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Arxtic.Application.Connectors;
using Arxtic.Application.Google;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Google;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors.Google;

/// <summary>
/// Google's sign-in with its file picker (CONTRACTS C36.1): the authorize URL, the token and revocation endpoints, whose
/// account it is and what was picked.
/// </summary>
public class GoogleOAuthProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private const string Redirect = "https://arxtic.example.org/api/connectors/google/callback";

    [Fact]
    public void TheAuthorizeUrl_OpensThePicker_ForPickedFilesOnly_WithOfflineAccess_Consent_AndPkce()
    {
        var url = new Uri(Provider(_ => Json("{}")).SignInUrl(Redirect, new SignInTicket("the-state", "the-verifier")));

        url.GetLeftPart(UriPartial.Path).Should().Be("https://accounts.google.com/o/oauth2/v2/auth");
        var query = HttpUtility.ParseQueryString(url.Query);
        query.AllKeys.Should().BeEquivalentTo("response_type", "client_id", "redirect_uri", "state", "scope", "code_challenge",
            "code_challenge_method", "access_type", "prompt", "trigger_onepick", "allow_multiple", "mimetypes");
        (query["response_type"], query["client_id"], query["redirect_uri"], query["state"]).Should().Be(("code", "client-1.apps.example", Redirect, "the-state"));
        query["scope"].Should().Be("https://www.googleapis.com/auth/drive.file", "the picker takes no other scope beside it");
        (query["trigger_onepick"], query["allow_multiple"]).Should().Be(("true", "true"));
        query["mimetypes"].Should().StartWith("application/vnd.google-apps.document,application/vnd.google-apps.spreadsheet,").And.NotContain("folder");
        query["code_challenge_method"].Should().Be("S256");
        (query["access_type"], query["prompt"]).Should().Be(("offline", "consent"));
    }

    [Fact]
    public async Task TheUrls_FollowTheSettings_AsTheE2eStackSetsThem()
    {
        var calls = new FakeHttpMessageHandler(_ => Json(File.ReadAllText(FakeGoogle.FixturePath("token.json"))));
        var provider = Provider(calls, new GoogleOptions
        {
            ClientId = "stub-google-client", ClientSecret = "stub-google-secret",
            ApiBaseUrl = "http://connector-stub:8080/google/api", OAuthBaseUrl = "http://connector-stub:8080/google/oauth/",
            AuthorizeUrl = "http://localhost:17886/google/accounts/o/oauth2/v2/auth"
        });

        provider.SignInUrl(Redirect, new SignInTicket("s", "v")).Should().StartWith("http://localhost:17886/google/accounts/o/oauth2/v2/auth?response_type=code&");
        await provider.ExchangeAsync("code", Redirect, "verifier", default);
        await provider.RevokeAsync(new OAuthTokens("ya29.access", "1//refresh"), default);

        calls.Requests.Select(r => r.RequestUri!.ToString()).Should().Equal(
            "http://connector-stub:8080/google/oauth/token", "http://connector-stub:8080/google/oauth/revoke");
    }

    [Fact]
    public async Task TheExchange_PostsTheCodeAndVerifier_ToGooglesTokenEndpoint_AndReadsItsAnswer()
    {
        var calls = new FakeHttpMessageHandler(_ => Json(File.ReadAllText(FakeGoogle.FixturePath("token.json"))));

        var tokens = await Provider(calls).ExchangeAsync("4/the-code", Redirect, "the-verifier", default);

        tokens.Should().Be(new OAuthTokens("ya29.stub-access-token", "1//stub-refresh-token", Now.AddSeconds(3599),
            "https://www.googleapis.com/auth/drive.file"));
        calls.Requests.Single().RequestUri!.ToString().Should().Be("https://oauth2.googleapis.com/token");
        var form = HttpUtility.ParseQueryString(calls.RequestBodies[0]);
        (form["grant_type"], form["code"], form["code_verifier"], form["redirect_uri"], form["client_id"], form["client_secret"])
            .Should().Be(("authorization_code", "4/the-code", "the-verifier", Redirect, "client-1.apps.example", "secret-1"));
    }

    [Fact]
    public async Task Disconnecting_RevokesAtGooglesRevocationEndpoint()
    {
        var calls = new FakeHttpMessageHandler(_ => Json("{}"));

        await Provider(calls).RevokeAsync(new OAuthTokens("ya29.stub-access-token", "1//stub-refresh-token"), default);

        calls.Requests.Single().RequestUri!.ToString().Should().Be("https://oauth2.googleapis.com/revoke");
        HttpUtility.ParseQueryString(calls.RequestBodies[0])["token"].Should().Be("1//stub-refresh-token");
    }

    [Fact]
    public async Task TheAccount_IsWhoDriveSaysItIs_LabelledWithTheName_NeverAnEmailAddress()
    {
        var calls = new FakeHttpMessageHandler(_ => Json(File.ReadAllText(FakeGoogle.FixturePath("about.json"))));

        var account = await Provider(calls).DescribeAsync(new OAuthTokens("ya29.access"), default);

        account.Should().Be(new OutsideProfile("google-user-1", "Google (Ada Stub)"));
        var request = calls.Requests.Single();
        Uri.UnescapeDataString(request.RequestUri!.ToString()).Should().Be("https://www.googleapis.com/drive/v3/about?fields=user(displayName,permissionId)");
        request.Headers.Authorization!.ToString().Should().Be("Bearer ya29.access");

        async Task<string> NameOf(string user) =>
            (await Provider(_ => Json($$$"""{"user":{"permissionId":"1"{{{user}}}}}""")).DescribeAsync(new OAuthTokens("t"), default)).Name;
        (await NameOf(""","displayName":"ada@example.com" """)).Should().Be("Google");
        (await NameOf("")).Should().Be("Google");
        (await NameOf($""","displayName":"{new string('n', 120)}" """)).Should().Be($"Google ({new string('n', 80)})");
    }

    [Fact]
    public async Task AnAnswerWithoutAnAccount_OrARefusal_FailsTheConnect()
    {
        foreach (var provider in new[]
                 {
                     Provider(_ => Json("""{"user":{"displayName":"Ada"}}""")), Provider(_ => Json("{}")),
                     Provider(_ => Json(File.ReadAllText(FakeGoogle.FixturePath("error-401.json")), HttpStatusCode.Unauthorized))
                 })
            await provider.Invoking(p => p.DescribeAsync(new OAuthTokens("t"), default)).Should().ThrowAsync<OAuthRefusedException>();
    }

    [Fact]
    public async Task ThePickedFiles_AreThoseTheAccountCanOpen_AndArxticCanRead()
    {
        var google = new FakeGoogle();
        google.Add(new FakeDriveFile("1docPolicy0123456789", "Travel policy", GoogleDriveReader.DocMime));
        google.Add(new FakeDriveFile("1imagePhoto012345678", "photo.png", "image/png"));
        google.Add(new FakeDriveFile("1docHidden0123456789", "Hidden", GoogleDriveReader.DocMime) { Access = "none" });
        var provider = new GoogleOAuthProvider(TestOutbound.On(() => google.Handler), new ManualTimeProvider(Now), Options.Create(FakeGoogle.Configured()));

        var files = await provider.PickedAsync(
            "1docPolicy0123456789, 1imagePhoto012345678,1docHidden0123456789,1docPolicy0123456789,../about", new OAuthTokens(FakeGoogle.Token), default);

        files.Should().Equal(new PickedFile("1docPolicy0123456789", "Travel policy", GoogleDriveReader.DocMime, Now));
        google.Paths.Should().HaveCount(3, "each ID once, and nothing that isn't one");
        (await provider.PickedAsync(null, new OAuthTokens(FakeGoogle.Token), default)).Should().BeEmpty();
    }

    [Fact]
    public void TheOldestPickedFilesGo_ButNotOneThatASourceReads()
    {
        static PickedFile File(string id) => new(id, id, GoogleDriveReader.DocMime, Now);
        var held = new FakeGoogle().Pick(Guid.NewGuid(), "ada", "read-by-a-source", "forgotten");
        var picked = Enumerable.Range(0, PickedFiles.Most).Select(i => File($"file-{i}")).ToList();

        using var kept = JsonDocument.Parse(PickedFiles.Add(held, picked, id => id == "read-by-a-source"));

        kept.RootElement.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("id").GetString()).Should().Equal([.. picked.Select(f => f.Id), "read-by-a-source"]);
    }

    [Theory]
    [InlineData("client", "secret", true)]
    [InlineData("client", "", false)]
    [InlineData("", "", false)]
    [InlineData(null, null, false)]
    [InlineData("  ", "secret", false)]
    public void ItIsConfigured_OnlyWithBothTheClientIdAndSecret(string? id, string? secret, bool configured) =>
        Provider(_ => Json("{}"), new GoogleOptions { ClientId = id, ClientSecret = secret }).Configured.Should().Be(configured);

    private static GoogleOAuthProvider Provider(Func<HttpRequestMessage, HttpResponseMessage> respond, GoogleOptions? options = null) =>
        Provider(new FakeHttpMessageHandler(respond), options);

    private static GoogleOAuthProvider Provider(FakeHttpMessageHandler handler, GoogleOptions? options = null) =>
        new(TestOutbound.On(() => handler), new ManualTimeProvider(Now),
            Options.Create(options ?? FakeGoogle.Configured()));

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
