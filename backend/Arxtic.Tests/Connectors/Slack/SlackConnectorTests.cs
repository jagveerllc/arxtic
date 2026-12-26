using System.Net;
using System.Text.Json;
using System.Web;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Slack;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Connectors.Slack;

/// <summary>
/// The Slack connector (CONTRACTS C38.2) against the fixtures: the newest message as the change signal, the window and
/// the caps, each message shape, mrkdwn as Markdown, display names, threads, and every refusal.
/// </summary>
public class SlackConnectorTests
{
    private readonly FakeSlack _slack = new();

    private (SlackConnector Connector, ConnectorCheck Check, FakeCredentialAccess Credentials) Setup(
        object? settings = null, CredentialKind kind = CredentialKind.Token, SlackDirectory? directory = null)
    {
        FakeCredentialAccess credentials = new();
        var connector = _slack.Connector(credentials, directory: directory);
        var check = new ConnectorCheck(connector, ConnectorType.Slack, JsonSerializer.Serialize(settings ?? new { channel = FakeSlack.Channel }));
        credentials.With(check.Source.ProjectId, ConnectorType.Slack, FakeSlack.Token, kind, accountId: FakeSlack.Team,
            metadata: """{"teamDomain":"acme-stub","botUserId":"U0BOT00001"}""");
        return (connector, check, credentials);
    }

    private static Dictionary<string, string?> Query(HttpRequestMessage request) =>
        HttpUtility.ParseQueryString(request.RequestUri!.Query) is var q ? q.AllKeys.ToDictionary(k => k!, k => q[k]) : [];

    [Fact]
    public async Task TheChannel_IsReadNewestFirst_AsMarkdown_WithDisplayNames()
    {
        var (connector, check, _) = Setup();

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.ContentType.Should().Be("text/markdown");
        fetch.Text.Should().Be("""
            **ada** · 2026-01-01 22:00 UTC: **Launch** is *on* for ~~Friday~~ Monday: see [the plan](https://example.org/plan) and run `make ship` & tell @Lin Chen in #launch. @here

            **Lin Chen** · 2026-01-01 20:00 UTC: Notes attached. (file: notes.pdf)

            **Lin Chen** · 2026-01-01 18:00 UTC: Also sent to the channel: the date is fixed.

            **ada** · 2026-01-01 17:00 UTC: When do we ship?

            **ada** · 2026-01-01 16:00 UTC: Kickoff at 10:00 UTC.
            Agenda in the doc.
            """);
        fetch.Text.Should().NotContain("@example.org", "a person's email address is never read").And.NotContain("Deployed build 42")
            .And.NotContain("has joined");
    }

    [Fact]
    public async Task TheValidator_IsTheNewestMessage_AndTheSameOneIsNotModified()
    {
        var (connector, check, _) = Setup();

        var first = await connector.FetchAsync(check.Source, null, default);
        _slack.Requests.Clear();
        var again = await connector.FetchAsync(check.Source, new ConnectorValidators(first.ETag, null), default);

        first.ETag.Should().Be("slack:C0STUB0001:1767304800.000600");
        again.NotModified.Should().BeTrue();
        _slack.Methods.Should().Equal("conversations.history");
        Query(_slack.Requests[0]).Should().BeEquivalentTo(new Dictionary<string, string?> { ["channel"] = FakeSlack.Channel, ["limit"] = "1" });

        _slack.History.Insert(0, FakeSlack.Message("Ship it.", minutesAgo: 1));
        var changed = await connector.FetchAsync(check.Source, new ConnectorValidators(first.ETag, null), default);
        changed.NotModified.Should().BeFalse();
        changed.Text.Should().StartWith("**ada** · 2026-01-02 11:59 UTC: Ship it.");
    }

    [Fact]
    public async Task AnEditTheHookReported_IsRead_ThoughTheNewestMessageIsTheSame()
    {
        var (connector, check, _) = Setup();
        var first = await connector.FetchAsync(check.Source, null, default);
        var older = _slack.History[^1];
        older["text"] = "Kickoff moved to 11:00 UTC.";

        var polled = await connector.FetchAsync(check.Source, new ConnectorValidators(first.ETag, null), default);
        var hinted = await connector.FetchAsync(check.Source, new ConnectorValidators(first.ETag, null, Hinted: true), default);

        polled.NotModified.Should().BeTrue("a poll sees only the newest message");
        hinted.NotModified.Should().BeFalse("message_changed reported it, so the channel is read");
        hinted.ETag.Should().Be(first.ETag);
        hinted.Text.Should().Contain("Kickoff moved to 11:00 UTC.");
    }

    [Fact]
    public async Task TheFetch_ReadsTheWindow_200AtATime_WithTheTokenOnlyInTheHeader()
    {
        var (connector, check, _) = Setup(new { channel = FakeSlack.Channel, windowDays = 3 });

        await connector.FetchAsync(check.Source, null, default);

        var history = _slack.Requests.Where(r => r.RequestUri!.AbsolutePath.EndsWith("/conversations.history")).ToList();
        Query(history[1]).Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["channel"] = FakeSlack.Channel, ["oldest"] = (FakeSlack.Now - TimeSpan.FromDays(3)).ToUnixTimeSeconds().ToString(), ["limit"] = "200"
        });
        _slack.Requests.Should().AllSatisfy(r =>
        {
            r.Headers.Authorization!.ToString().Should().Be($"Bearer {FakeSlack.Token}");
            r.RequestUri!.Query.Should().NotContain(FakeSlack.Token);
        });
    }

    [Fact]
    public async Task OldMessages_FallOutOfTheWindow()
    {
        var (connector, check, _) = Setup(new { channel = FakeSlack.Channel, windowDays = 1 });
        _slack.History.Add(FakeSlack.Message("Two days ago.", minutesAgo: 2 * 24 * 60));

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().NotContain("Two days ago.");
        fetch.Items.Should().HaveCount(5);
    }

    [Fact]
    public async Task MaxMessages_CapsWhatIsKept_AcrossPages()
    {
        var (connector, check, _) = Setup(new { channel = FakeSlack.Channel, maxMessages = 250 });
        _slack.History.Clear();
        for (var i = 0; i < 400; i++)
            _slack.History.Add(FakeSlack.Message($"Message {i}", minutesAgo: i + 1));

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Items.Should().HaveCount(250);
        fetch.Items![0].Title.Should().Be("Message 0");
        fetch.Items[^1].Title.Should().Be("Message 249");
        _slack.Methods.Count(m => m == "conversations.history").Should().Be(3, "the newest one, then two pages");
        Query(_slack.Requests.Last(r => r.RequestUri!.AbsolutePath.EndsWith("/conversations.history")))["cursor"].Should().Be("200");
    }

    [Fact]
    public async Task EachMessage_IsAnItem_WithItsLinkInTheWorkspace()
    {
        var (connector, check, _) = Setup();

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Items!.Select(i => i.Key).Should().Equal(
            "slack:C0STUB0001:1767304800.000600", "slack:C0STUB0001:1767297600.000400", "slack:C0STUB0001:1767290400.000250",
            "slack:C0STUB0001:1767286800.000200", "slack:C0STUB0001:1767283200.000100");
        var first = fetch.Items![0];
        first.Url.Should().Be("https://acme-stub.slack.com/archives/C0STUB0001/p1767304800000600");
        first.PublishedAt.Should().Be(new DateTimeOffset(2026, 1, 1, 22, 0, 0, TimeSpan.Zero));
        first.Title.Should().Be("Launch is on for Friday Monday: see the plan and run make ship & tell @Lin Chen");
        first.Title!.Length.Should().BeLessThanOrEqualTo(80);
        first.Text.Should().StartWith("ada: **Launch**");
        fetch.Items![1].Text.Should().Be("Lin Chen: Notes attached. (file: notes.pdf)");
    }

    [Fact]
    public async Task Threads_AreReadWhenAskedFor_WithinTheCap()
    {
        var (connector, check, _) = Setup(new { channel = FakeSlack.Channel, includeThreads = true });

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().Contain("""
            **ada** · 2026-01-01 17:00 UTC: When do we ship?

              ↳ **Lin Chen** · 2026-01-01 17:30 UTC: Friday, if the tests pass.
            """);
        _slack.Methods.Count(m => m == "conversations.replies").Should().Be(1);
        Query(_slack.Requests.Single(r => r.RequestUri!.AbsolutePath.EndsWith("/conversations.replies")))["ts"].Should().Be("1767286800.000200");
        fetch.Items!.Select(i => i.Key).Should().Contain("slack:C0STUB0001:1767288600.000210")
            .And.ContainSingle(k => k == "slack:C0STUB0001:1767290400.000250", "a broadcast reply is read once");
    }

    [Fact]
    public async Task WithThreads_ANewReply_IsReadThoughTheNewestMessageIsTheSame()
    {
        var (connector, check, _) = Setup(new { channel = FakeSlack.Channel, includeThreads = true });
        var first = await connector.FetchAsync(check.Source, null, default);
        var reply = FakeSlack.Message("A new reply.", minutesAgo: 5, user: "U0LIN00002");
        reply["thread_ts"] = "1767286800.000200";
        _slack.Replies.Add(reply);

        var again = await connector.FetchAsync(check.Source, new ConnectorValidators(first.ETag, null), default);

        again.NotModified.Should().BeFalse("a reply doesn't move the channel's newest message");
        again.ETag.Should().Be(first.ETag);
        again.Text.Should().Contain("↳ **Lin Chen** · 2026-01-02 11:55 UTC: A new reply.");
    }

    [Fact]
    public async Task Threads_ShareTheMessageCap()
    {
        var (connector, check, _) = Setup(new { channel = FakeSlack.Channel, includeThreads = true, maxMessages = 5 });

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Items.Should().HaveCount(5, "the five top-level messages fill the cap, so no reply is read");
        _slack.Methods.Should().NotContain("conversations.replies");
    }

    [Fact]
    public async Task WithoutIncludeThreads_NoRepliesAreRead()
    {
        var (connector, check, _) = Setup();

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().NotContain("Friday, if the tests pass.");
        _slack.Methods.Should().NotContain("conversations.replies");
    }

    [Fact]
    public async Task BotMessages_AreReadOnlyWhenAskedFor()
    {
        var (connector, check, _) = Setup(new { channel = FakeSlack.Channel, includeBots = true });

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().Contain("**Deploy bot** · 2026-01-01 21:00 UTC: Deployed build 42.").And.NotContain("has joined");
    }

    [Fact]
    public async Task AChannelName_IsResolvedOnce_AndCachedForAnHour()
    {
        var directory = new SlackDirectory(_slack.Time);
        var (connector, check, _) = Setup(new { channel = "#launch" }, directory: directory);

        var first = await connector.FetchAsync(check.Source, null, default);
        await connector.FetchAsync(check.Source, null, default);

        first.ETag.Should().StartWith("slack:C0STUB0001:", "the resolved ID, which the app hook matches events by");
        _slack.Methods.Count(m => m == "conversations.list").Should().Be(1);
        Query(_slack.Requests.First(r => r.RequestUri!.AbsolutePath.EndsWith("/conversations.list")))
            .Should().Contain(new KeyValuePair<string, string?>("types", "public_channel,private_channel"));

        _slack.Time.Advance(TimeSpan.FromMinutes(61));
        await connector.FetchAsync(check.Source, null, default);
        _slack.Methods.Count(m => m == "conversations.list").Should().Be(2);
    }

    [Fact]
    public async Task AnUnknownChannelName_FailsTheCheck()
    {
        var (_, check, _) = Setup(new { channel = "#nowhere" });

        (await check.CheckAsync()).Error.Should().Be("Slack has no channel #nowhere that the bot can see: check the name, or invite the bot.");
    }

    [Theory]
    [InlineData("error-channel-not-found.json", "Slack answered channel_not_found: C0STUB0001 is gone, or the bot can't see it.")]
    [InlineData("error-not-in-channel.json", "Invite the Slack bot to C0STUB0001 (Slack answered not_in_channel).")]
    [InlineData("error-missing-scope.json", "The Slack token lacks a scope Arxtic needs (missing_scope): channels:history, channels:read, groups:history, groups:read and users:read.")]
    public async Task ARefusal_SaysWhatToDo_WithoutSlacksText(string fixture, string error)
    {
        var (_, check, _) = Setup();
        _slack.Fail("conversations.history", fixture);

        (await check.CheckAsync()).Error.Should().Be(error);
    }

    [Theory]
    [InlineData("no_permission")]
    [InlineData("access_denied")]
    [InlineData("team_access_not_granted")]
    public async Task AnAccessRefusalForTheChannel_FailsOnlyThisCheck_AndKeepsTheConnection(string code)
    {
        var (_, check, credentials) = Setup();
        _slack.Fail("conversations.history", () => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"ok":false,"error":"{{code}}"}""", System.Text.Encoding.UTF8, "application/json")
        });

        (await check.CheckAsync()).Error.Should()
            .Be($"Slack refused access to C0STUB0001 ({code}): invite the bot to it, and check that the app may read it.");
        credentials.Refused.Should().BeEmpty("the token works: reconnecting wouldn't help, and other channels still read");
    }

    [Fact]
    public async Task RateLimits_PostponeTheCheck_ByStatusOrByCode()
    {
        var (_, check, _) = Setup();
        _slack.Fail("conversations.history", () => FakeSlack.RateLimited(30));

        var limited = await check.CheckAsync();

        (limited.Outcome, limited.RetryAfter).Should().Be((SourceCheckOutcome.Busy, TimeSpan.FromSeconds(30)));
        _slack.Fail("conversations.history", "error-ratelimited.json");
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Busy);
        check.Snapshots.Snapshots.Should().BeEmpty();
    }

    [Fact]
    public async Task ARevokedToken_NeedsReconnecting()
    {
        var (_, check, credentials) = Setup();
        _slack.ValidTokens.Clear();

        (await check.CheckAsync()).Error.Should().Be("Slack account isn't connected any more. Connect it again.");
        credentials.Refused.Should().ContainSingle();
    }

    [Fact]
    public async Task ARefusedOAuthToken_IsRefreshedOnce()
    {
        var (connector, check, credentials) = Setup(kind: CredentialKind.OAuth);
        _slack.ValidTokens.Clear();
        _slack.ValidTokens.Add("xoxb-refreshed");
        credentials.Renewed = "xoxb-refreshed";

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Items.Should().NotBeEmpty();
        credentials.Refused.Should().ContainSingle();
    }

    [Fact]
    public async Task APersonWhoCantBeLookedUp_ShowsByTheirId()
    {
        var (connector, check, _) = Setup();
        _slack.Users.Remove("U0LIN00002");

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().Contain("**U0LIN00002** · 2026-01-01 20:00 UTC").And.Contain("tell @U0LIN00002 in #launch");
    }

    [Fact]
    public async Task AnEmptyWindow_SaysSo()
    {
        var (connector, check, _) = Setup(new { channel = FakeSlack.Channel, windowDays = 1 });
        _slack.History.Clear();

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().Be("No messages in C0STUB0001 in the last 1 days.");
        fetch.ETag.Should().Be("slack:C0STUB0001:");
    }

    [Fact]
    public void TheCatalogEntry_OffersTokens_OAuthOnceSetUp_AndTheAppHookOnceSignedAndOn()
    {
        FakeCredentialAccess credentials = new();
        var plain = _slack.Connector(credentials).Describe();
        var full = _slack.Connector(credentials, new SlackOptions { ClientId = "c", ClientSecret = "s", SigningSecret = "sig" }, hooksEnabled: true).Describe();
        var hooksOff = _slack.Connector(credentials, new SlackOptions { SigningSecret = "sig" }).Describe();

        plain.Should().BeEquivalentTo(new
        {
            Type = ConnectorType.Slack, Label = "Slack", Group = ConnectorGroup.Chat, CredentialProvider = "slack", Credential = CredentialNeed.Required,
            CredentialKinds = new[] { CredentialKind.Token }, HookModes = Array.Empty<HookMode>(), AppHook = false, ListsItems = true,
            DefaultInterval = CheckInterval.Hourly, Available = true
        });
        plain.Fields.Select(f => (f.Key, f.Kind, f.Required)).Should().Equal(
            ("channel", ConfigFieldKind.Text, true), ("windowDays", ConfigFieldKind.Number, false), ("maxMessages", ConfigFieldKind.Number, false),
            ("includeThreads", ConfigFieldKind.Boolean, false), ("includeBots", ConfigFieldKind.Boolean, false));
        (plain.Fields[1].Min, plain.Fields[1].Max, plain.Fields[2].Max).Should().Be((1, 30, 1000));
        full.CredentialKinds.Should().Equal(CredentialKind.Token, CredentialKind.OAuth);
        full.AppHook.Should().BeTrue();
        hooksOff.AppHook.Should().BeFalse("the app hook needs Sources:Hooks:Enabled too");
    }
}
