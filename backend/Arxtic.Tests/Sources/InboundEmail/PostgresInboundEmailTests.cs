using System.Text;
using Arxtic.Application.Common;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Connectors.InboundEmail;
using Arxtic.Infrastructure.Database;
using Arxtic.Infrastructure.Projects;
using Arxtic.Infrastructure.Sources;
using Arxtic.Infrastructure.Sources.Hooks;
using Arxtic.Infrastructure.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Sources.InboundEmail;

/// <summary>
/// Inbound email on a real, freshly migrated database (CONTRACTS C40.4): CR1's tables as the store uses them, a
/// repeated Message-ID stored once, pruning, cascades, and the whole MIME corpus delivered through the receiver and read
/// back by the connector. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresInboundEmailTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Corpus = Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "InboundEmail", "corpus");

    [PostgresFact]
    public async Task TheStore_KeepsAddressesAndMessages_OnceEach_AndLosesThemWithTheSource()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var source = await SourceAsync(services);
        var hash = InboundAddressTemplate.Hash("abcdefghijklmnopqrst");

        await using (var scope = services.CreateAsyncScope())
        {
            var store = Store(scope);
            await store.AddAddressAsync(new InboundAddress(source.Id, hash, "v1.envelope", Now), default);
            await store.SaveChangesAsync(default);

            (await store.FindAddressesAsync([hash, InboundAddressTemplate.Hash("other")], default)).Should().ContainSingle().Which.SourceId.Should().Be(source.Id);
            (await store.ListAddressesAsync([source.Id, Guid.NewGuid()], default)).Keys.Should().Equal(source.Id);

            var first = Message(source.Id, "id-1", Now.AddMinutes(-2), attachments: [new InboundAttachment("ünïcode.csv", "text/csv", 10, "a,b\n1,2"), new InboundAttachment("x.zip", "application/zip", 99, null)]);
            (await store.TryAddMessageAsync(first, default)).Should().BeTrue();
            (await store.TryAddMessageAsync(Message(source.Id, "id-1", Now), default)).Should().BeFalse("one per Message-ID");
            (await store.TryAddMessageAsync(Message(source.Id, "id-2", Now, sender: null, undated: true), default)).Should().BeTrue();
            (await store.HasMessageAsync(source.Id, first.MessageIdHash, default)).Should().BeTrue();
            (await store.HasMessageAsync(Guid.NewGuid(), first.MessageIdHash, default)).Should().BeFalse();
            (await store.CountReceivedSinceAsync(source.Id, Now.AddMinutes(-1), default)).Should().Be(1);

            var recent = await store.ListRecentAsync(source.Id, Now.AddDays(-1), 10, default);
            recent.Select(m => m.Subject).Should().Equal("Subject id-2", "Subject id-1");
            recent[0].SenderName.Should().BeNull();
            recent[0].SentAt.Should().BeNull();
            recent[1].SentAt.Should().Be(Now.AddHours(-1));
            recent[1].Attachments.Should().BeEquivalentTo(first.Attachments);
            (await store.ListRecentAsync(source.Id, Now.AddDays(-1), 1, default)).Should().ContainSingle();

            // hook_deliveries, as the route uses it: recorded by the hook store, seen, and forgotten after our own failure.
            (await new SourceHookStore(scope.ServiceProvider.GetRequiredService<SourcesDbContext>())
                .TryRecordDeliveryAsync("mailgun", "token-1", Now, default)).Should().BeTrue();
            (await store.HasDeliveryAsync("mailgun", "token-1", default)).Should().BeTrue();
            (await store.HasDeliveryAsync("ses", "token-1", default)).Should().BeFalse();
            await store.ForgetDeliveryAsync("mailgun", "token-1", default);
            (await store.HasDeliveryAsync("mailgun", "token-1", default)).Should().BeFalse();
        }

        (await database.TextAsync("SELECT jsonb_typeof(attachments) FROM inbound_messages LIMIT 1")).Should().Be("array");
        await AddAsync<SourcesDbContext>(services, db => db.Sources.Remove(db.Sources.Single(s => s.Id == source.Id)));
        (await database.TextAsync("SELECT count(*) FROM inbound_messages")).Should().Be("0");
        (await database.TextAsync("SELECT count(*) FROM inbound_addresses")).Should().Be("0");
    }

    [PostgresFact]
    public async Task Pruning_DropsOldMessages_AndThoseBeyondTheNewestPerSource()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var source = await SourceAsync(services);
        var other = await SourceAsync(services);
        await using var scope = services.CreateAsyncScope();
        var store = Store(scope);
        await store.TryAddMessageAsync(Message(source.Id, "ancient", Now.AddDays(-91)), default);
        for (var i = 0; i < 4; i++)
            await store.TryAddMessageAsync(Message(source.Id, $"recent-{i}", Now.AddHours(-i)), default);
        await store.TryAddMessageAsync(Message(other.Id, "other", Now.AddHours(-10)), default);

        (await store.PruneAsync(Now.AddDays(-90), 3, default)).Should().Be(2);

        (await store.ListRecentAsync(source.Id, Now.AddYears(-1), 10, default)).Select(m => m.Subject)
            .Should().Equal("Subject recent-0", "Subject recent-1", "Subject recent-2");
        (await store.ListRecentAsync(other.Id, Now.AddYears(-1), 10, default)).Should().ContainSingle();
    }

    [PostgresFact]
    public async Task TheCorpus_DeliveredThroughTheReceiver_IsStoredAndReadBack()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var source = await SourceAsync(services);
        var options = Options.Create(new InboundEmailOptions
        {
            Format = "mime", AddressTemplate = "{token}@in.example.org", Secret = "mime-secret-0123456789"
        });
        await AddAsync<SourcesDbContext>(services, db => db.InboundAddresses.Add(new InboundAddress(source.Id,
            InboundAddressTemplate.Hash("abcdefghijklmnopqrst"), TestCredentials.App().Seal(StoredSecrets.InboundAddress, source.Id, "abcdefghijklmnopqrst"), Now)));
        var checks = new FakeSourceCheckRequests();
        var files = Directory.GetFiles(Corpus, "*.eml").Order().ToList();

        foreach (var file in files.Append(files[0]))
        {
            await using var scope = services.CreateAsyncScope();
            var answer = await Receiver(scope, options, checks).ReceiveAsync(new InboundEmailRequest(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = "Bearer mime-secret-0123456789" },
                File.ReadAllBytes(file), DateTimeOffset.UtcNow), default);
            answer.Kind.Should().Be(Arxtic.Application.Sources.Hooks.HookAnswerKind.Accepted, Path.GetFileName(file));
        }

        // Every message but the spam is stored, once (the first is delivered twice).
        (await database.TextAsync("SELECT count(*) FROM inbound_messages")).Should().Be((files.Count - 1).ToString());
        checks.Requests.Should().HaveCount(files.Count - 1);
        (await database.TextAsync("SELECT count(*) FROM inbound_messages WHERE sent_at IS NULL")).Should().Be("1", "only the undated one");

        await using (var scope = services.CreateAsyncScope())
        {
            var sourceRow = (await new SourceRepository(scope.ServiceProvider.GetRequiredService<SourcesDbContext>())
                .GetByIdAsync(source.Id))!;
            var connector = new InboundEmailConnector(Store(scope), options, TimeProvider.System);
            var settings = """{"maxMessages":200}""";
            var fetch = await connector.FetchAsync(new Source(sourceRow.ProjectId, ConnectorType.InboundEmail, "Inbox", settings), null, default);
            fetch.Items.Should().BeEmpty("another source's messages aren't read");
            fetch = await connector.FetchAsync(sourceRow, null, default);
            fetch.Items.Should().HaveCount(Math.Min(files.Count - 1, InboundEmailSettings.DefaultMaxMessages));
            fetch.Text.Should().Contain("Attachment report.pdf:\nQuarterly revenue grew twelve percent")
                .And.Contain("NUL here: and bell: and done.").And.NotContain("\0");
        }
    }

    [PostgresFact]
    public async Task ACutThatWouldSplitAnEmojiPair_AndACharsetDotNetRefuses_StillStore()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var source = await SourceAsync(services);
        var options = Options.Create(new InboundEmailOptions
        {
            Format = "mime", AddressTemplate = "{token}@in.example.org", Secret = "mime-secret-0123456789"
        });
        await AddAsync<SourcesDbContext>(services, db => db.InboundAddresses.Add(new InboundAddress(source.Id,
            InboundAddressTemplate.Hash("abcdefghijklmnopqrst"), TestCredentials.App().Seal(StoredSecrets.InboundAddress, source.Id, "abcdefghijklmnopqrst"), Now)));
        string Word(string text) => $"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}?=";
        var raw = $"From: {Word(new string('n', 199) + "😀")} <ada@example.org>\r\nTo: abcdefghijklmnopqrst@in.example.org\r\n" +
                  $"Subject: {Word(new string('s', 499) + "😀 tail")}\r\nMessage-ID: <pairs@example.org>\r\n" +
                  "Content-Type: multipart/mixed; boundary=\"x\"\r\n\r\n--x\r\nContent-Type: text/plain\r\n\r\nBody.\r\n" +
                  "--x\r\nContent-Type: text/plain; charset=utf-7\r\nContent-Disposition: attachment; filename=\"" + new string('f', 197) + "😀.txt\"\r\n\r\n" +
                  "+AGEAYgBj-\r\n--x--\r\n";
        var checks = new FakeSourceCheckRequests();

        await using (var scope = services.CreateAsyncScope())
        {
            var answer = await Receiver(scope, options, checks).ReceiveAsync(new InboundEmailRequest(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = "Bearer mime-secret-0123456789" },
                Encoding.UTF8.GetBytes(raw), DateTimeOffset.UtcNow), default);
            answer.Kind.Should().Be(Arxtic.Application.Sources.Hooks.HookAnswerKind.Accepted);
        }

        checks.Requests.Should().ContainSingle("it was stored");
        await using (var scope = services.CreateAsyncScope())
        {
            var stored = (await Store(scope).ListRecentAsync(source.Id, Now.AddYears(-1), 10, default)).Single();
            stored.Subject.Should().HaveLength(499).And.Be(new string('s', 499));
            stored.SenderName.Should().Be(new string('n', 199));
            stored.Attachments.Single().Name.Should().Be(new string('f', 196) + ".txt", "cut before the pair, keeping the extension");
            stored.Attachments.Single().Text.Should().NotBeNull("UTF-7 is read as UTF-8, not refused");
        }
    }

    private static InboundEmailReceiver Receiver(AsyncServiceScope scope, IOptions<InboundEmailOptions> options, FakeSourceCheckRequests checks)
    {
        var sources = scope.ServiceProvider.GetRequiredService<SourcesDbContext>();
        var parser = new InboundMailParser();
        return new InboundEmailReceiver(
            options, parser,
            new InboundMessageBuilder(new InboundHtml(new InboundHtmlGate()), parser, new DocumentParser(NullLogger<DocumentParser>.Instance), options,
                NullLogger<InboundMessageBuilder>.Instance),
            new InboundEmailStore(sources), new SourceHookStore(sources),
            new SourceRepository(sources),
            new ProjectRepository(scope.ServiceProvider.GetRequiredService<ProjectsDbContext>()),
            new WorkspaceRepository(scope.ServiceProvider.GetRequiredService<WorkspacesDbContext>()), TimeProvider.System,
            new FakeSnsClient(), checks, NullLogger<InboundEmailReceiver>.Instance);
    }

    private static InboundMessage Message(Guid sourceId, string messageId, DateTime receivedAt, string? sender = "Ada é", bool undated = false,
        IEnumerable<InboundAttachment>? attachments = null) =>
        new(sourceId, receivedAt, InboundMessageBuilder.MessageIdHash(messageId, ""), sender, $"Subject {messageId}",
            undated ? null : Now.AddHours(-1), $"Body of {messageId} 😀", attachments ?? [], 1234);

    private static InboundEmailStore Store(AsyncServiceScope scope) => new(scope.ServiceProvider.GetRequiredService<SourcesDbContext>());

    private static async Task<ServiceProvider> MigratedAsync(TemporaryDatabase database)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Database"] = database.ConnectionString })
            .Build();
        var services = new ServiceCollection().AddLogging().AddArxticDatabase(configuration).BuildServiceProvider();
        await database.MigrateAsync();
        return services;
    }

    private static async Task AddAsync<TContext>(ServiceProvider services, Action<TContext> add) where TContext : DbContext
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();
        add(db);
        await db.SaveChangesAsync();
    }

    private static async Task<Source> SourceAsync(ServiceProvider services)
    {
        var team = TestWorkspaces.Team(slug: $"acme-{Guid.NewGuid():N}"[..20]);
        await AddAsync<WorkspacesDbContext>(services, db => db.Workspaces.Add(team));
        var project = new Project("Roadmap", team.Id, Guid.NewGuid());
        await AddAsync<ProjectsDbContext>(services, db => db.Projects.Add(project));
        var source = new Source(project.Id, ConnectorType.InboundEmail, "Inbox", null);
        await AddAsync<SourcesDbContext>(services, db => db.Sources.Add(source));
        return source;
    }
}
