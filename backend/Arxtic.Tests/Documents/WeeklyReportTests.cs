using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Reports;
using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Domain.LiveSections;
using Arxtic.Tests.Embeds;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Channels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>
/// Weekly reports (CONTRACTS C12.4) on PostgreSQL: who sets one up and who can get it, the version made at its time, once
/// however many workers sweep, what its readers and the channel are told, and what happens when a part of it fails. Needs
/// <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class WeeklyReportTests : IAsyncLifetime
{
    private readonly TemporaryDatabase? _database = PostgresFactAttribute.ServerConnectionString is null ? null : TemporaryDatabase.Create();
    private readonly FakeCollabClient _collab = new();
    private readonly RecordingChannels _channels = new();
    private readonly ManualTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private ArxticApiFactory _factory = null!;
    private HttpClient _owner = null!;
    private HttpClient _viewer = null!;
    private Guid _document;
    private string? _summary;

    public async Task InitializeAsync()
    {
        if (_database is null)
            return;
        _collab.RecordVersion = async (document, reason, name, _) =>
        {
            var id = Guid.NewGuid();
            await _database.ExecuteAsync($"""
                INSERT INTO document_versions (id, document_id, number, state, content, markdown, reason, name, summary, editor_user_ids, created_at)
                SELECT '{id}', '{document}', COALESCE(MAX(number), 0) + 1, '\x00', jsonb_build_object(), '', '{reason}', '{name}',
                       {(_summary is null ? "NULL" : $"'{_summary}'")}, ARRAY[]::uuid[], '{_clock.Now:O}'
                FROM document_versions WHERE document_id = '{document}'
                """);
            return new CollabVersionRef(id, 1);
        };
        _factory = new ArxticApiFactory(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = _database.ConnectionString, ["Database:Migrate"] = "startup", ["Features:push"] = "true"
            },
            services => services.AddSingleton<ICollabClient>(_collab).AddSingleton<IChannels>(_channels),
            inMemoryUsers: false);
        _owner = _factory.SignedIn("user|olivia", "Olivia", TestWorkspaces.TeamEntry());
        _viewer = _factory.SignedIn("user|vera", "Vera", TestWorkspaces.TeamEntry(role: "viewer"));
        (await _viewer.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        var project = await (await _owner.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Market" })).Content.ReadFromJsonAsync<JsonElement>();
        _document = await PostgresEmbedTests.DocumentAsync(_owner, project.GetProperty("id").GetGuid(), "Rivals");
    }

    public async Task DisposeAsync()
    {
        if (_database is null)
            return;
        await _factory.DisposeAsync();
        await _database.DisposeAsync();
    }

    [PostgresFact]
    public async Task EditorsSetItUp_ForMembersWhoCanOpenTheDocument()
    {
        var none = await _owner.GetFromJsonAsync<JsonElement>(Url);
        none.GetProperty("report").ValueKind.Should().Be(JsonValueKind.Null);
        none.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().Equal("Olivia", "Vera");
        var (olivia, vera) = (await UserAsync("olivia"), await UserAsync("vera"));
        none.GetProperty("you").GetGuid().Should().Be(olivia);

        var saved = await SaveAsync(olivia, vera);
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var report = (await _owner.GetFromJsonAsync<JsonElement>(Url)).GetProperty("report");
        (report.GetProperty("weekday").GetString(), report.GetProperty("time").GetString(), report.GetProperty("timezone").GetString())
            .Should().Be(("Monday", "08:30", "Europe/Berlin"));
        report.GetProperty("readers").GetArrayLength().Should().Be(2);
        var next = TimeZoneInfo.ConvertTimeFromUtc(report.GetProperty("nextAt").GetDateTime(), TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));
        (next.DayOfWeek, next.Hour, next.Minute).Should().Be((DayOfWeek.Monday, 8, 30));

        (await _viewer.GetAsync(Url)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _viewer.DeleteAsync(Url)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await SaveAsync()).StatusCode.Should().Be(HttpStatusCode.BadRequest, "it goes to somebody");
        (await SaveAsync(Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _owner.PutAsJsonAsync(Url, new { weekday = "Monday", time = "8 am", timezone = "UTC", readers = new[] { olivia } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await _database!.ExecuteAsync($"UPDATE documents SET restricted = true WHERE id = '{_document}'");
        (await _owner.GetFromJsonAsync<JsonElement>(Url)).GetProperty("people").EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().Equal("Olivia");
        (await SaveAsync(vera)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await _owner.DeleteAsync(Url)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _owner.DeleteAsync(Url)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _database.ScalarAsync("SELECT count(*) FROM weekly_reports")).Should().Be(0);
    }

    [PostgresFact]
    public async Task AtItsTime_OneIsMade_AndItsReadersAndTheChannelHearWhatChanged()
    {
        await SaveAsync(await UserAsync("olivia"), await UserAsync("vera"));
        var slot = await NextAsync();
        await SweepAsync(slot.AddMinutes(-1));
        (await ReportsAsync()).Should().Be(0);

        _clock.Now = slot.AddMinutes(1);
        await Task.WhenAll(SweepAsync(slot.AddMinutes(1)), SweepAsync(slot.AddMinutes(1)));
        await SweepAsync(slot.AddMinutes(10));
        (await ReportsAsync()).Should().Be(1, "two workers make one");
        (await NextAsync()).Should().BeCloseTo(slot.AddDays(7), TimeSpan.FromHours(1), "in a week, whatever the clocks do");
        Emails().Select(e => e.GetProperty("accountSub").GetString()).Should().BeEquivalentTo("user|olivia", "user|vera");
        Emails()[0].GetProperty("intro").GetString().Should().StartWith("It's the first one.");

        await AppliedAsync("Orbit now costs $12.", slot.AddDays(3));
        _summary = "Changed since the last report: Prices.";
        slot = await NextAsync();
        _clock.Now = slot.AddMinutes(1);
        await SweepAsync(slot.AddMinutes(1));
        (await ReportsAsync()).Should().Be(2);
        var version = await _database!.TextAsync("SELECT id::text FROM document_versions ORDER BY number DESC LIMIT 1");
        var email = Emails()[^1];
        email.GetProperty("subject").GetString().Should().StartWith("Rivals: report of ");
        email.GetProperty("intro").GetString().Should().Be(_summary);
        email.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()).Should().Equal("Orbit now costs $12.");
        email.GetProperty("action").GetProperty("url").GetString().Should().EndWith($"/w/acme/d/{_document}?panel=history&version={version}");

        var post = _channels.Posts[^1].Message;
        (post.Event, post.Detail, post.Place).Should().Be((SectionEvents.Report, _summary, "Rivals · Market"));
        var told = (await _viewer.GetFromJsonAsync<JsonElement>("/api/notifications")).GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        (told.GetProperty("kind").GetString(), told.GetProperty("quote").GetString(), told.GetProperty("url").GetString())
            .Should().Be(("WeeklyReport", _summary, $"/w/acme/d/{_document}?panel=history&version=report"));
    }

    [PostgresFact]
    public async Task WhenEmailFails_ItIsTriedAgain_WithTheReportItMade()
    {
        await SaveAsync(await UserAsync("olivia"));
        var slot = await NextAsync();
        _clock.Now = slot.AddMinutes(1);
        _factory.Accounts.Email = "away";
        await SweepAsync(slot.AddMinutes(1));
        await SweepAsync(slot.AddMinutes(2));
        (await ReportsAsync()).Should().Be(1);
        _channels.Posts.Should().HaveCount(1);
        _factory.Accounts.Requests.Clear();

        _factory.Accounts.Email = "queued";
        await SweepAsync(slot.AddMinutes(1) + WeeklyReportSweep.RetryAfter);
        Emails().Should().HaveCount(1);
        (await ReportsAsync()).Should().Be(1);
        _channels.Posts.Should().HaveCount(1);
        (await NextAsync()).Should().BeAfter(slot.AddDays(6));
    }

    [PostgresFact]
    public async Task WhenTheReportIsMadeButNotAnswered_ItsReadersAndTheChannelHearOnTheNextTry_Once()
    {
        await SaveAsync(await UserAsync("vera"));
        var slot = await NextAsync();
        _clock.Now = slot.AddMinutes(1);
        var record = _collab.RecordVersion!;
        _collab.RecordVersion = async (document, reason, name, user) =>
        {
            await record(document, reason, name, user);
            throw new CollabUnavailableException("The collab service didn't answer in time.");
        };
        await SweepAsync(slot.AddMinutes(1));
        (await ReportsAsync()).Should().Be(1);
        _channels.Posts.Should().BeEmpty();

        await SweepAsync(slot.AddMinutes(1) + WeeklyReportSweep.RetryAfter);
        await SweepAsync(slot.AddMinutes(2) + 2 * WeeklyReportSweep.RetryAfter);
        (await ReportsAsync()).Should().Be(1);
        _channels.Posts.Should().HaveCount(1);
        Emails().Should().HaveCount(1);
        (await _viewer.GetFromJsonAsync<JsonElement>("/api/notifications")).GetProperty("items").GetArrayLength().Should().Be(1);
    }

    [PostgresFact]
    public async Task ItSkipsADocumentInTheTrash_AReaderWhoLostAccess_AndTheChannelOfARestrictedOne()
    {
        var (olivia, vera) = (await UserAsync("olivia"), await UserAsync("vera"));
        await SaveAsync(olivia, vera);
        await _database!.ExecuteAsync($"UPDATE documents SET deleted_at = now() WHERE id = '{_document}'");
        var slot = await NextAsync();
        await SweepAsync(slot.AddMinutes(1));
        (await ReportsAsync()).Should().Be(0);

        await _database.ExecuteAsync($"UPDATE documents SET deleted_at = NULL, restricted = true WHERE id = '{_document}'");
        slot = await NextAsync();
        await SweepAsync(slot.AddDays(2));
        (await ReportsAsync()).Should().Be(0, "a report two days late is no Monday's report");

        slot = await NextAsync();
        _clock.Now = slot.AddMinutes(1);
        await SweepAsync(slot.AddMinutes(1));
        Emails().Select(e => e.GetProperty("accountSub").GetString()).Should().Equal("user|olivia");
        _channels.Posts.Should().BeEmpty("anyone may read the channel");
    }

    [PostgresFact]
    public async Task SomeoneRemovedFromTheTeam_WhoNeverSignedInAgain_GetsNoReportAndNoMessageOnADevice()
    {
        var (olivia, vera) = (await UserAsync("olivia"), await UserAsync("vera"));
        await SaveAsync(olivia, vera);
        foreach (var name in new[] { "olivia", "vera" })
            await _database!.ExecuteAsync($"""
                INSERT INTO "PushDevices" ("Id", "Subject", "AddressHash", "Subscription", "ChangedAt") VALUES ('{Guid.NewGuid()}', 'user|{name}', '{name}', '', now())
                """);
        _factory.Accounts.Memberships["user|vera"] = "[]";
        var slot = await NextAsync();
        _clock.Now = slot.AddMinutes(1);

        // Without Accounts nobody knows who is still in the Team, so the report waits.
        _factory.Accounts.Away = true;
        await SweepAsync(slot.AddMinutes(1));
        (await ReportsAsync()).Should().Be(0);
        _factory.Accounts.Away = false;

        var workspace = Guid.Parse((await _database!.TextAsync($"SELECT workspace_id::text FROM documents WHERE id = '{_document}'"))!);
        await using (var scope = _factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<NotificationSender>().SendAsync([.. new[] { olivia, vera }.Select(person => new NotificationDraft(
                workspace, person, NotificationKind.ReviewDue, NotificationSubject.Document(_document), "Rivals is due for review", ""))], default);
        (await _database.TextAsync("""
            SELECT string_agg(d."Subject", ',') FROM "PushPosts" p JOIN "PushDevices" d ON d."Id" = p."DeviceId"
            """)).Should().Be("user|olivia");

        await SweepAsync(slot.AddMinutes(1) + WeeklyReportSweep.RetryAfter);
        (await ReportsAsync()).Should().Be(1);
        Emails().Select(e => e.GetProperty("accountSub").GetString()).Should().Equal("user|olivia");
    }

    private string Url => $"/api/workspaces/acme/documents/{_document}/report";

    private Task<HttpResponseMessage> SaveAsync(params Guid[] readers) =>
        _owner.PutAsJsonAsync(Url, new { weekday = "Monday", time = "08:30", timezone = "Europe/Berlin", readers });

    private async Task<Guid> UserAsync(string name) => Guid.Parse((await _database!.TextAsync($"""SELECT "Id"::text FROM "Users" WHERE "Sub" = 'user|{name}'"""))!);

    private Task<long> ReportsAsync() => _database!.ScalarAsync("SELECT count(*) FROM document_versions WHERE reason = 'Report'");

    private async Task<DateTimeOffset> NextAsync() =>
        DateTimeOffset.FromUnixTimeSeconds(await _database!.ScalarAsync("SELECT extract(epoch FROM next_at)::bigint FROM weekly_reports"));

    private List<JsonElement> Emails()
    {
        lock (_factory.Accounts.Requests)
            return _factory.Accounts.Requests.Where(r => r.Line == "POST /v1/emails").Select(r => r.Body).ToList();
    }

    private async Task SweepAsync(DateTimeOffset at)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await ActivatorUtilities.CreateInstance<WeeklyReportSweep>(scope.ServiceProvider, new ManualTimeProvider(at)).SweepAsync(default);
    }

    private async Task AppliedAsync(string summary, DateTimeOffset at)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var suggestions = scope.ServiceProvider.GetRequiredService<ISuggestionRepository>();
        var workspace = Guid.Parse((await _database!.TextAsync($"SELECT workspace_id::text FROM documents WHERE id = '{_document}'"))!);
        await suggestions.AddAsync(Suggestion.ForAuthor(Guid.NewGuid(), workspace, _document, null, SuggestionAuthorKind.Agent, null, "Weekly check",
            summary, [new SuggestionEditDraft("b1", "replace", "Orbit is $12", SuggestionEditVerdict.Ok, [], [])], at.UtcDateTime));
        await suggestions.SaveChangesAsync();
        await _database.ExecuteAsync($"UPDATE suggestions SET status = 'Accepted', resolved_at = '{at:O}'");
    }
}
