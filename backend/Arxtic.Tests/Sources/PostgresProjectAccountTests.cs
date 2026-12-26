using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Database;
using Arxtic.Infrastructure.Sources;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Arxtic.Tests.Sources;

/// <summary>
/// Projects' accounts, hooks and inbound mail (CONTRACTS C33.1, C34.1, C40.4) on a real database. Needs
/// <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public class PostgresProjectAccountTests
{
    private static readonly DateTime Now = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);

    [PostgresFact]
    public async Task AProjectHasOneAccountPerService_AndConnectingAnotherTakesItsPlace()
    {
        await using var database = TemporaryDatabase.Create();
        await database.MigrateAsync();
        var (project, person) = (Guid.NewGuid(), Guid.NewGuid());
        await using var services = BuildServices(database.ConnectionString);
        await using var scope = services.CreateAsyncScope();
        var projects = scope.ServiceProvider.GetRequiredService<IProjectAccountRepository>();
        var accounts = scope.ServiceProvider.GetRequiredService<IOutsideAccounts>();
        var acme = new OutsideProfile("T0001", "Slack (Acme)");

        var first = await accounts.ConnectAsync(new NewOutsideAccount(project, "slack", acme, person) { Key = "xoxb-first" }, default);
        await accounts.ConnectAsync(new NewOutsideAccount(Guid.NewGuid(), "slack", acme, person) { Key = "xoxb-first" }, default);
        (await projects.ListByAccountAsync(ConnectorType.Slack, "T0001", default)).Should().HaveCount(2);
        (await projects.ListByAccountAsync(ConnectorType.Notion, "T0001", default)).Should().BeEmpty();

        await projects.SetRefusedAsync([first.Id], DateTimeOffset.UtcNow, default);
        (await projects.FindAsync(project, ConnectorType.Slack, default))!.RefusedAt.Should().NotBeNull();

        var other = new NewOutsideAccount(project, "slack", new OutsideProfile("T0002", "Slack (Other)"), person) { Key = "xoxb-second" };
        await accounts.Invoking(a => a.ConnectAsync(other, default)).Should()
            .ThrowAsync<DbUpdateException>("two people who connect at the same time can't leave a project with two accounts");
        (await accounts.ConnectAsync(other with { Replaces = first.Id }, default)).Id.Should().Be(first.Id);
        (await projects.ListAsync(project, default)).Should().ContainSingle()
            .Which.Should().Match<OutsideAccount>(a => a.ExternalId == "T0002" && a.RefusedAt == null);

        var credential = await new CredentialAccess(projects, accounts).GetAsync(project, ConnectorType.Slack, default);
        (credential.Kind, credential.AccessToken).Should().Be((CredentialKind.Token, "xoxb-second"));
        (await database.TextAsync($"""SELECT "Token" FROM "OutsideAccounts" WHERE "Id" = '{first.Id}'""")).Should().NotContain("xoxb");
    }

    [PostgresFact]
    public async Task HooksAndInboundMail_AreDeletedWithTheirSource_AndKeysAreUnique()
    {
        await using var database = TemporaryDatabase.Create();
        await database.MigrateAsync();
        var source = new Source(Guid.NewGuid(), ConnectorType.InboundEmail, "Inbox");
        var other = new Source(Guid.NewGuid(), ConnectorType.WebPage, "Page", """{"url":"https://example.com"}""");
        var hash = new string('a', 64);

        await using var services = BuildServices(database.ConnectionString);
        await using (var scope = services.CreateAsyncScope())
        {
            var context = Context(scope);
            context.Sources.AddRange(source, other);
            context.SourceHooks.Add(new SourceHook(source.Id, "abcdefghijklmnopqrstuv", HookMode.Token, "v1.envelope", enabled: false, null, Now));
            context.InboundAddresses.Add(new InboundAddress(source.Id, hash, "v1.token", Now));
            context.InboundMessages.Add(new InboundMessage(source.Id, Now, hash, "Alice", "Hello", Now.AddMinutes(-5), "Body",
                [new InboundAttachment("notes.txt", "text/plain", 12, "hello")], 1234));
            context.HookDeliveries.Add(new HookDelivery("github", "delivery-1", Now));
            await context.SaveChangesAsync();
        }

        (await database.TextAsync("SELECT enabled::text || ' ' || mode FROM source_hooks")).Should().Be("false Token",
            "a hook made disabled stays disabled: the column's default doesn't override it");
        (await database.TextAsync("SELECT attachments->0->>'name' || ' ' || (attachments->0->>'size') FROM inbound_messages"))
            .Should().Be("notes.txt 12");

        await using (var scope = services.CreateAsyncScope())
        {
            var context = Context(scope);
            context.HookDeliveries.Add(new HookDelivery("github", "delivery-1", Now.AddMinutes(1)));
            var duplicate = () => context.SaveChangesAsync();
            (await duplicate.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>()
                .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var context = Context(scope);
            context.SourceHooks.Add(new SourceHook(other.Id, "abcdefghijklmnopqrstuv", HookMode.GitHub, "v1.other", true, null, Now));
            var sameHookId = () => context.SaveChangesAsync();
            (await sameHookId.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>()
                .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        }

        await database.ExecuteAsync($"""DELETE FROM "Sources" WHERE "Id" = '{source.Id}'""");

        (await database.ScalarAsync("SELECT count(*) FROM source_hooks")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM inbound_addresses")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM inbound_messages")).Should().Be(0);
        (await database.TextAsync("""SELECT "HookPendingAt" IS NULL FROM "Sources" """)).Should().Be("True");
    }

    private static SourcesDbContext Context(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<SourcesDbContext>();

    private static ServiceProvider BuildServices(string connectionString) =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton(TestCredentials.App())
            .AddOutsideAccounts<SourcesDbContext>()
            .AddScoped<IProjectAccountRepository, ProjectAccountRepository>()
            .AddArxticDatabase(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Database"] = connectionString })
                .Build())
            .BuildServiceProvider();
}
