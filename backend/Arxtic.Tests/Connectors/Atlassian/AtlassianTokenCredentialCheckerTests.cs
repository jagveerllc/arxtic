using System.Net;
using System.Text;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Connectors.Atlassian;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using FluentValidation;
using Xunit;

namespace Arxtic.Tests.Connectors.Atlassian;

/// <summary>
/// A pasted token of Jira or Confluence (CONTRACTS C39.1, C33.3): the site is checked against the outbound rules before anything is
/// sent, then one call checks the token. The account is the site's origin; nothing returned or thrown holds
/// the token.
/// </summary>
public class AtlassianTokenCredentialCheckerTests
{
    private static AtlassianTokenCredentialChecker Checker(FakeHttpMessageHandler handler, params string[] allowedHosts) =>
        new(AtlassianProduct.Jira, TestOutbound.On(handler, allowedHosts), TestOutbound.Allow(allowedHosts));

    private static FakeHttpMessageHandler Myself(string flavor = "cloud") =>
        IssueFixtures.Handler(_ => IssueFixtures.Answer(IssueFixtures.Read("jira", $"myself-{flavor}.json")));

    [Fact]
    public async Task Cloud_ChecksTheTokenWithBasicAuth_AndDescribesTheSite()
    {
        var handler = Myself();

        var account = await Checker(handler).CheckAsync("api-token-1",
            TestCredentials.Json("""{"site":"https://Your-Team.atlassian.net/","flavor":"Cloud","email":" mia@example.org "}"""), default);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.RequestUri!.ToString().Should().Be("https://your-team.atlassian.net/rest/api/3/myself");
        Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)).Should().Be("mia@example.org:api-token-1");
        account.Id.Should().Be("https://your-team.atlassian.net");
        account.Name.Should().Be("Jira (your-team.atlassian.net)");
        account.Details.Should().Be("""{"site":"https://your-team.atlassian.net","flavor":"cloud","email":"mia@example.org"}""");
        account.ToString().Should().NotContain("api-token-1");
    }

    [Fact]
    public async Task DataCenter_UsesTheBearerToken_AndKeepsTheContextPath_WithoutAnEmail()
    {
        var handler = Myself("datacenter");

        var account = await Checker(handler).CheckAsync("pat-1",
            TestCredentials.Json("""{"site":"https://jira.example.org:8443/jira/","flavor":"datacenter","email":"ignored@example.org"}"""), default);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.RequestUri!.ToString().Should().Be("https://jira.example.org:8443/jira/rest/api/2/myself");
        request.Headers.Authorization!.ToString().Should().Be("Bearer pat-1");
        account.Id.Should().Be("https://jira.example.org:8443");
        account.Name.Should().Be("Jira (jira.example.org)");
        account.Details.Should().Be("""{"site":"https://jira.example.org:8443/jira","flavor":"datacenter"}""");
    }

    [Theory]
    [InlineData("""{"flavor":"cloud","email":"a@b.org"}""", "metadata.site")]
    [InlineData("""{"site":"your-team.atlassian.net","flavor":"cloud","email":"a@b.org"}""", "metadata.site")]
    [InlineData("""{"site":"ftp://jira.example.org","flavor":"cloud","email":"a@b.org"}""", "metadata.site")]
    [InlineData("""{"site":"http://jira.example.org","flavor":"cloud","email":"a@b.org"}""", "metadata.site")]
    [InlineData("""{"site":"https://user:pw@jira.example.org","flavor":"cloud","email":"a@b.org"}""", "metadata.site")]
    [InlineData("""{"site":"https://jira.example.org/?next=/x","flavor":"cloud","email":"a@b.org"}""", "metadata.site")]
    [InlineData("""{"site":"https://10.0.0.5","flavor":"datacenter"}""", "metadata.site")]
    [InlineData("""{"site":"https://127.0.0.1","flavor":"datacenter"}""", "metadata.site")]
    [InlineData("""{"site":"https://169.254.169.254","flavor":"datacenter"}""", "metadata.site")]
    [InlineData("""{"site":"https://localhost","flavor":"datacenter"}""", "metadata.site")]
    [InlineData("""{"site":"https://jira.example.org"}""", "metadata.flavor")]
    [InlineData("""{"site":"https://jira.example.org","flavor":"server"}""", "metadata.flavor")]
    [InlineData("""{"site":"https://jira.example.org","flavor":"cloud"}""", "metadata.email")]
    [InlineData("""{"site":"https://jira.example.org","flavor":"cloud","email":"not an email"}""", "metadata.email")]
    [InlineData("""{"site":"https://jira.example.org","flavor":"cloud","email":"a:b@c.org"}""", "metadata.email")]
    public async Task BadMetadata_Is400_BeforeAnythingIsSent(string metadata, string key)
    {
        var handler = Myself();

        var act = () => Checker(handler).CheckAsync("token", TestCredentials.Json(metadata), default);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors.Should().ContainSingle().Which.PropertyName.Should().Be(key);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ASiteOnThisNetwork_NeedsItsHostListed()
    {
        var metadata = TestCredentials.Json("""{"site":"https://10.0.0.9","flavor":"datacenter"}""");
        var handler = Myself("datacenter");

        await ((Func<Task>)(() => Checker(handler).CheckAsync("pat-1", metadata, default))).Should().ThrowAsync<ValidationException>();
        handler.Requests.Should().BeEmpty();

        (await Checker(handler, "10.0.0.9").CheckAsync("pat-1", metadata, default)).Id.Should().Be("https://10.0.0.9");
    }

    [Fact]
    public async Task An401_IsCredentialRejected()
    {
        var handler = IssueFixtures.Handler(_ => IssueFixtures.Answer("""{"errorMessages":["Client must be authenticated"]}""", HttpStatusCode.Unauthorized));

        var act = () => Checker(handler).CheckAsync("wrong",
            TestCredentials.Json("""{"site":"https://your-team.atlassian.net","flavor":"cloud","email":"mia@example.org"}"""), default);

        var rejected = (await act.Should().ThrowAsync<CredentialRejectedException>()).Which;
        rejected.Code.Should().Be("credential-rejected");
        rejected.Message.Should().Be("Reconnect Jira: Jira didn't accept the token with that email address.");
        rejected.Message.Should().NotContain("wrong");
    }

    [Fact]
    public async Task Confluence_AsksItsOwnApi_AtTheSiteWithoutWiki()
    {
        var handler = IssueFixtures.Handler(_ => IssueFixtures.Answer(IssueFixtures.Read("confluence", "user-current.json")));

        var account = await new AtlassianTokenCredentialChecker(AtlassianProduct.Confluence, TestOutbound.On(handler), TestOutbound.Allow()).CheckAsync(
            "api-token-1", TestCredentials.Json("""{"site":"https://your-team.atlassian.net/wiki/","flavor":"cloud","email":"mia@example.org"}"""), default);

        handler.Requests.Should().ContainSingle().Which.RequestUri!.ToString().Should().Be("https://your-team.atlassian.net/wiki/rest/api/user/current");
        account.Name.Should().Be("Confluence (your-team.atlassian.net)");
        account.Details.Should().Contain("\"site\":\"https://your-team.atlassian.net\"");
    }

    [Fact]
    public async Task Confluence_AnsweringNobody_IsCredentialRejected()
    {
        var handler = IssueFixtures.Handler(_ => IssueFixtures.Answer(IssueFixtures.Read("confluence", "user-anonymous.json")));

        var act = () => new AtlassianTokenCredentialChecker(AtlassianProduct.Confluence, TestOutbound.On(handler), TestOutbound.Allow()).CheckAsync(
            "wrong", TestCredentials.Json("""{"site":"https://wiki.example.org","flavor":"datacenter"}"""), default);

        (await act.Should().ThrowAsync<CredentialRejectedException>()).Which.Message.Should().Be("Reconnect Confluence: Confluence didn't accept the token.");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "There's no Jira REST API at that site (404)")]
    public async Task ASiteWithoutJira_Is400(HttpStatusCode status, string message)
    {
        var handler = IssueFixtures.Handler(_ => IssueFixtures.Answer("{}", status));

        var act = () => Checker(handler).CheckAsync("pat",
            TestCredentials.Json("""{"site":"https://jira.example.org","flavor":"datacenter"}"""), default);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors.Single().ErrorMessage.Should().StartWith(message);
    }

    [Fact]
    public async Task ARedirectElsewhere_SaysWhereTo_AndTheTokenStaysOnTheFirstHop()
    {
        var handler = IssueFixtures.Handler(request => request.RequestUri!.Host == "jira.example.org"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://login.example.net/rest/api/2/myself") } }
            : IssueFixtures.Answer(IssueFixtures.Read("jira", "myself-datacenter.json")));

        var act = () => Checker(handler).CheckAsync("pat",
            TestCredentials.Json("""{"site":"https://jira.example.org","flavor":"datacenter"}"""), default);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors.Single().ErrorMessage.Should().Contain("(login.example.net)");
        handler.Requests.Should().HaveCount(2);
        handler.Requests[1].Headers.Authorization.Should().BeNull();
    }

    [Fact]
    public async Task AnUnreachableSite_Is400()
    {
        var handler = IssueFixtures.Handler(_ => throw new HttpRequestException("Name or service not known"));

        var act = () => Checker(handler).CheckAsync("pat",
            TestCredentials.Json("""{"site":"https://jira.example.org","flavor":"datacenter"}"""), default);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors.Single().ErrorMessage.Should().Be("Arxtic couldn't reach Jira at that site.");
    }
}
