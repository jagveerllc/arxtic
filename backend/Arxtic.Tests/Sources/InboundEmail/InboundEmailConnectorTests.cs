using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.InboundEmail;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Sources.InboundEmail;

/// <summary>
/// The InboundEmail connector (CONTRACTS C40.5): it reads the stored messages of its window, the newest
/// <c>maxMessages</c> first, as items and as text, with <c>email:&lt;newest id&gt;</c> as its validator; and the daily
/// pruning.
/// </summary>
public sealed class InboundEmailConnectorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryInboundEmailStore _store = new();
    private readonly ManualTimeProvider _time = new(Now);

    private static InboundEmailOptions On => new() { Format = "mime", AddressTemplate = "{token}@in.example.org", Secret = "mime-secret-0123456789" };

    private InboundEmailConnector Connector(InboundEmailOptions? options = null) => new(_store, Options.Create(options ?? On), _time);

    private static Source Source(string? config = null) => new(Guid.NewGuid(), ConnectorType.InboundEmail, "Inbox", config);

    private InboundMessage Add(Source source, string subject, TimeSpan ago, DateTime? sentAt = null, string? sender = "Ada Lovelace",
        string body = "Body.", params InboundAttachment[] attachments)
    {
        var message = new InboundMessage(source.Id, (Now - ago).UtcDateTime, InboundMessageBuilder.MessageIdHash(subject, body), sender, subject,
            sentAt, body, attachments, 100);
        _store.Messages.Add(message);
        return message;
    }

    [Fact]
    public async Task ItReadsTheWindowsNewestMessages_AsItemsAndText_NewestFirst()
    {
        var source = Source("""{"windowDays":7,"maxMessages":2}""");
        Add(source, "Too old", TimeSpan.FromDays(8));
        var older = Add(source, "Older", TimeSpan.FromDays(3), sentAt: new DateTime(2026, 12, 5, 9, 15, 0, DateTimeKind.Utc));
        var newer = Add(source, "Newer", TimeSpan.FromHours(1), sender: null, body: new string('b', 3000),
            attachments: [new InboundAttachment("notes.txt", "text/plain", 12, "Read me."), new InboundAttachment("setup.exe", "application/x-msdownload", 2_500_000, null)]);
        Add(source, "Oldest in window", TimeSpan.FromDays(5));
        Add(Source(), "Another source", TimeSpan.FromHours(2));

        var fetch = await Connector().FetchAsync(source, null, default);

        fetch.ETag.Should().Be($"email:{newer.Id:D}");
        fetch.Items!.Select(i => (i.Key, i.Title)).Should().Equal(($"email:{newer.MessageIdHash}", "Newer"), ($"email:{older.MessageIdHash}", "Older"));
        fetch.Items![0].Url.Should().BeNull();
        fetch.Items[0].PublishedAt.Should().Be(new DateTimeOffset(newer.ReceivedAt, TimeSpan.Zero), "no sent time: the time received");
        fetch.Items[1].PublishedAt.Should().Be(new DateTimeOffset(2026, 12, 5, 9, 15, 0, TimeSpan.Zero));
        fetch.Items[0].Text.Should().HaveLength(2000);
        fetch.Text.Should().StartWith("## Newer\n\n2026-12-08 11:00 UTC\n\nbbb")
            .And.Contain("\nAttachment notes.txt:\nRead me.\n")
            .And.Contain("\nAttachment setup.exe: (application/x-msdownload, 2.4 MB, not read)\n")
            .And.Contain("## Older\n\nAda Lovelace · 2026-12-05 09:15 UTC\n\nBody.")
            .And.NotContain("Too old").And.NotContain("Oldest in window").And.NotContain("Another source");
        fetch.Text.IndexOf("## Newer", StringComparison.Ordinal).Should().BeLessThan(fetch.Text.IndexOf("## Older", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheValidator_IsTheNewestMessage_SoNothingNewIsNotModified()
    {
        var source = Source();
        Add(source, "First", TimeSpan.FromHours(2));
        var connector = Connector();

        var first = await connector.FetchAsync(source, null, default);
        (await connector.FetchAsync(source, new ConnectorValidators(first.ETag, null), default)).NotModified.Should().BeTrue();

        _time.Advance(TimeSpan.FromMinutes(1));
        Add(source, "Second", TimeSpan.Zero);
        var second = await connector.FetchAsync(source, new ConnectorValidators(first.ETag, null), default);
        second.NotModified.Should().BeFalse();
        second.Items.Should().HaveCount(2);
    }

    [Fact]
    public async Task WithNoMail_ItSaysSo_AndChecksFine()
    {
        var fetch = await Connector().FetchAsync(Source(), null, default);

        fetch.NotModified.Should().BeFalse();
        fetch.Text.Should().Be("No email has arrived in the last 30 days.");
        fetch.Items.Should().BeEmpty();
        fetch.ETag.Should().Be("email:none");
    }

    [Fact]
    public async Task ASubjectlessMessage_IsTitledSo()
    {
        var source = Source();
        Add(source, "", TimeSpan.FromHours(1));

        var fetch = await Connector().FetchAsync(source, null, default);

        fetch.Items!.Single().Title.Should().Be("(no subject)");
        fetch.Text.Should().StartWith("## (no subject)");
    }

    [Fact]
    public void Settings_AndTheCatalogEntry_FollowTheServerSetting()
    {
        Connector().Describe().Available.Should().BeTrue();
        Connector(new InboundEmailOptions()).Describe().Available.Should().BeFalse();
        Connector().Describe().Should().BeEquivalentTo(new
        {
            Type = ConnectorType.InboundEmail, Group = ConnectorGroup.Email, CredentialProvider = (string?)null, Credential = CredentialNeed.None,
            HookModes = Array.Empty<HookMode>(), AppHook = false, ListsItems = true
        });
        Connector().ValidateConfig("""{"windowDays":0}""").Should().Contain("windowDays");
        Connector().ValidateConfig(null).Should().BeNull();
        Connector(new InboundEmailOptions()).ValidateConfig("{}").Should().BeNull("renaming a source works while inbound email is off");
    }

    [Fact]
    public async Task Pruning_DropsOldMessages_AndThoseBeyondTheNewestPerSource_OnceADay()
    {
        var source = Source();
        var other = Source();
        Add(source, "Ancient", TimeSpan.FromDays(91));
        for (var i = 0; i < 4; i++)
            Add(source, $"Recent {i}", TimeSpan.FromHours(i + 1));
        Add(other, "Other", TimeSpan.FromHours(1));
        var clock = new InboundMessagePruneClock();
        var options = On;
        options.MaxMessagesPerSource = 3;
        var sweep = new InboundMessagePruneSweep(_store, clock, Options.Create(new Arxtic.Application.Sources.SourcesOptions()), Options.Create(options),
            _time, NullLogger<InboundMessagePruneSweep>.Instance);

        await sweep.SweepAsync(default);

        _store.Messages.Where(m => m.SourceId == source.Id).Select(m => m.Subject).Should().BeEquivalentTo(["Recent 0", "Recent 1", "Recent 2"]);
        _store.Messages.Should().Contain(m => m.SourceId == other.Id);
        Add(source, "Later", TimeSpan.Zero);
        await sweep.SweepAsync(default);
        _store.Messages.Count(m => m.SourceId == source.Id).Should().Be(4, "once a day");
    }
}
