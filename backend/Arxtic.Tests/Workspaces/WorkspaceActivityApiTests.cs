using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.Sharing;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Arxtic.Tests.Sharing.SharingHarness;

namespace Arxtic.Tests.Workspaces;

/// <summary>
/// The activity log (CONTRACTS C50) through the API: what sharing, the Signed link, public pages and API keys
/// record, that a repeat which changes nothing records nothing, who may read it, its filter and pages, targets that are
/// gone, and that a failed write never fails the change.
/// </summary>
public sealed class WorkspaceActivityApiTests : IAsyncLifetime
{
    private SharingHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new SharingHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task Sharing_AndTheSignedLink_AreLogged_NewestFirst()
    {
        var owner = _h.As(_h.Owner);
        var share = await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/shares"), new { userId = _h.Gus.Id, access = "View" }),
            HttpStatusCode.Created);
        var shareId = share.GetProperty("id").GetGuid();
        await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/shares"), new { userId = _h.Gus.Id, access = "View" }),
            HttpStatusCode.Created);
        await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"document-shares/{shareId}"), new { access = "Comment" }), HttpStatusCode.OK);

        var link = await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "View" }), HttpStatusCode.OK);
        var token = link.GetProperty("url").GetString()!.Split('/')[^1];
        await JsonAsync(await _h.As(_h.Gwen).PostAsync($"/api/links/{token}/redeem", null), HttpStatusCode.OK);
        await JsonAsync(await _h.As(_h.Gwen).PostAsync($"/api/links/{token}/redeem", null), HttpStatusCode.OK);
        await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "View" }), HttpStatusCode.OK);
        await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "Comment" }), HttpStatusCode.OK);
        await JsonAsync(await owner.DeleteAsync(_h.Url($"documents/{_h.Doc.Id}/link")), HttpStatusCode.NoContent);
        await JsonAsync(await owner.DeleteAsync(_h.Url($"documents/{_h.Doc.Id}/link")), HttpStatusCode.NoContent);
        await JsonAsync(await owner.DeleteAsync(_h.Url($"document-shares/{shareId}")), HttpStatusCode.NoContent);

        var log = await JsonAsync(await _h.As(_h.Admin).GetAsync(_h.Url("activity")), HttpStatusCode.OK);
        var items = log.GetProperty("items").EnumerateArray().ToList();
        items.Select(e => e.GetProperty("action").GetString()).Should().Equal(
            "share.removed", "link.revoked", "link.changed", "link.redeemed", "link.created", "share.changed", "share.added");
        items.Select(e => e.GetProperty("id").GetInt64()).Should().BeInDescendingOrder();
        items.Should().AllSatisfy(e => e.GetProperty("category").GetString().Should().Be("sharing"));
        log.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);

        var added = items[^1];
        added.GetProperty("actor").GetProperty("name").GetString().Should().Be("Olivia");
        added.GetProperty("person").GetProperty("name").GetString().Should().Be("Gus");
        added.GetProperty("target").GetProperty("kind").GetString().Should().Be("document");
        added.GetProperty("target").GetProperty("id").GetGuid().Should().Be(_h.Doc.Id);
        added.GetProperty("target").GetProperty("label").GetString().Should().Be("Competitor brief");
        added.GetProperty("target").GetProperty("exists").GetBoolean().Should().BeTrue();
        added.GetProperty("from").ValueKind.Should().Be(JsonValueKind.Null);
        added.GetProperty("to").GetString().Should().Be("View");
        (items[^2].GetProperty("from").GetString(), items[^2].GetProperty("to").GetString()).Should().Be(("View", "Comment"));

        var redeemed = items[3];
        redeemed.GetProperty("actor").GetProperty("name").GetString().Should().Be("Gwen");
        redeemed.GetProperty("person").GetProperty("name").GetString().Should().Be("Gwen");
        redeemed.GetProperty("to").GetString().Should().Be("View");
        (items[2].GetProperty("from").GetString(), items[2].GetProperty("to").GetString()).Should().Be(("View", "Comment"));
        items[1].GetProperty("from").GetString().Should().Be("Comment");
        items[0].GetProperty("person").GetProperty("name").GetString().Should().Be("Gus");
        items[0].GetProperty("from").GetString().Should().Be("Comment");
    }

    [Fact]
    public async Task OnlyOwnersAndAdmins_ReadTheLog_FilteredAndInPages()
    {
        var owner = _h.As(_h.Owner);
        foreach (var person in new[] { _h.Gus, _h.Gwen, _h.Tess })
            await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/shares"), new { userId = person.Id, access = "View" }),
                HttpStatusCode.Created);
        await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { showCitations = true }), HttpStatusCode.OK);

        (await owner.GetAsync(_h.Url("activity"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _h.As(_h.Member).GetAsync(_h.Url("activity"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Viewer).GetAsync(_h.Url("activity"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Gus).GetAsync(_h.Url("activity"))).StatusCode.Should().Be(HttpStatusCode.NotFound, "a guest isn't a member");
        (await _h.As(_h.Outsider).GetAsync(_h.Url("activity"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Outsider).GetFromJsonAsync<JsonElement>(_h.Url("activity", _h.Other))).GetProperty("items").GetArrayLength()
            .Should().Be(0, "each workspace has its own log");

        var first = await JsonAsync(await owner.GetAsync(_h.Url("activity?category=sharing&limit=2")), HttpStatusCode.OK);
        first.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("person").GetProperty("name").GetString())
            .Should().Equal("Tess", "Gwen");
        var cursor = first.GetProperty("nextCursor").GetString();
        var second = await JsonAsync(await owner.GetAsync(_h.Url($"activity?category=sharing&limit=2&cursor={cursor}")), HttpStatusCode.OK);
        second.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("person").GetProperty("name").GetString()).Should().Equal("Gus");
        second.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);

        var pages = await JsonAsync(await owner.GetAsync(_h.Url("activity?category=public_pages")), HttpStatusCode.OK);
        pages.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("action").GetString()).Should().Equal("page.published");

        foreach (var query in new[] { "category=everything", "cursor=nonsense" })
            (await owner.GetAsync(_h.Url($"activity?{query}"))).StatusCode.Should().Be(HttpStatusCode.BadRequest, query);
    }

    [Fact]
    public async Task PublicPages_AndApiKeys_AreLogged_OnceForEachChange()
    {
        var owner = _h.As(_h.Owner);
        var page = _h.Url($"documents/{_h.Doc.Id}/public-page");
        await JsonAsync(await owner.PutAsJsonAsync(page, new { showCitations = true }), HttpStatusCode.OK);
        await JsonAsync(await owner.PutAsJsonAsync(page, new { showCitations = true }), HttpStatusCode.OK);
        await JsonAsync(await _h.As(_h.Admin).PutAsJsonAsync(page, new { showCitations = false }), HttpStatusCode.OK);
        await JsonAsync(await owner.DeleteAsync(page), HttpStatusCode.NoContent);
        await JsonAsync(await owner.DeleteAsync(page), HttpStatusCode.NoContent);

        var made = await JsonAsync(await _h.As(_h.Member).PostAsJsonAsync(_h.Url("api-keys"),
            new { name = "Claude Code", scopes = new[] { "suggest", "read" } }), HttpStatusCode.Created);
        var keyId = made.GetProperty("key").GetProperty("id").GetGuid();
        await JsonAsync(await _h.As(_h.Admin).DeleteAsync(_h.Url($"api-keys/{keyId}")), HttpStatusCode.NoContent);
        await JsonAsync(await _h.As(_h.Admin).DeleteAsync(_h.Url($"api-keys/{keyId}")), HttpStatusCode.NotFound);

        var items = (await owner.GetFromJsonAsync<JsonElement>(_h.Url("activity"))).GetProperty("items").EnumerateArray().ToList();
        items.Select(e => e.GetProperty("action").GetString()).Should().Equal(
            "agent_token.revoked", "agent_token.created", "page.unpublished", "page.changed", "page.published");
        items[1].GetProperty("actor").GetProperty("name").GetString().Should().Be("Max");
        items[1].GetProperty("person").ValueKind.Should().Be(JsonValueKind.Null, "it is the maker's own key");
        items[1].GetProperty("target").GetProperty("label").GetString().Should().Be("Claude Code");
        items[1].GetProperty("target").GetProperty("exists").GetBoolean().Should().BeFalse("a key has no page to link to");
        items[1].GetProperty("to").GetString().Should().Be("read suggest");
        items[0].GetProperty("actor").GetProperty("name").GetString().Should().Be("Ada");
        items[0].GetProperty("person").GetProperty("name").GetString().Should().Be("Max");
        items[0].GetProperty("category").GetString().Should().Be("agents");
        items[3].GetProperty("actor").GetProperty("name").GetString().Should().Be("Ada");
        items[4].GetProperty("category").GetString().Should().Be("public_pages");
    }

    [Fact]
    public async Task ATargetThatIsGone_KeepsItsName_AndOneThatWasRenamed_ShowsItsNewName()
    {
        var owner = _h.As(_h.Owner);
        var gone = _h.AddDocument(_h.Acme, _h.Roadmap, _h.Owner, "Old plan");
        await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"documents/{gone.Id}/link"), new { access = "View" }), HttpStatusCode.OK);
        await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "View" }), HttpStatusCode.OK);
        _h.Documents.Documents.Remove(gone);
        _h.Doc.Rename("Competitor brief 2027");

        var items = (await owner.GetFromJsonAsync<JsonElement>(_h.Url("activity"))).GetProperty("items").EnumerateArray().ToList();
        var targets = items.Select(e => e.GetProperty("target")).ToList();
        (targets[0].GetProperty("label").GetString(), targets[0].GetProperty("exists").GetBoolean()).Should().Be(("Competitor brief 2027", true));
        (targets[1].GetProperty("label").GetString(), targets[1].GetProperty("exists").GetBoolean()).Should().Be(("Old plan", false));
    }

    [Fact]
    public async Task AWriteThatFails_NeverFailsTheChange()
    {
        _h.Factory.Activity.FailWrites = true;

        await JsonAsync(await _h.As(_h.Owner).PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/shares"), new { userId = _h.Gus.Id, access = "View" }),
            HttpStatusCode.Created);

        _h.Sharing.Shares.Should().ContainSingle(s => s.UserId == _h.Gus.Id);
        _h.Factory.Activity.Entries.Should().BeEmpty();
    }

    [Fact]
    public void AnEntry_IsOneLine_WithinItsLimits_AndOnlyOfKnownKinds()
    {
        var entry = WorkspaceActivity.Create(Guid.NewGuid(), WorkspaceActions.ShareAdded, DateTime.UtcNow, Guid.NewGuid(),
            targetKind: ActivityTargetKinds.Document, targetId: Guid.NewGuid(), targetLabel: "Line one\n  line two\t" + new string('x', 400),
            from: "a\r\nb");

        entry.TargetLabel.Should().StartWith("Line one line two x").And.HaveLength(WorkspaceActivity.MaxTargetLabelLength);
        entry.From.Should().Be("a b");
        FluentActions.Invoking(() => WorkspaceActivity.Create(Guid.NewGuid(), "share.teleported", DateTime.UtcNow, null))
            .Should().Throw<RuleException>();
        FluentActions.Invoking(() => WorkspaceActivity.Create(Guid.NewGuid(), WorkspaceActions.ShareAdded, DateTime.UtcNow, null, targetKind: "spaceship"))
            .Should().Throw<RuleException>();

        var actions = WorkspaceActions.Categories.SelectMany(c => c.Value).ToList();
        actions.Should().OnlyHaveUniqueItems();
        typeof(WorkspaceActions).GetFields().Where(f => f.IsLiteral && ((string)f.GetValue(null)!).Contains('.'))
            .Select(f => (string)f.GetValue(null)!).Should().BeEquivalentTo(actions, "every action is in one category");
    }

    [Fact]
    public async Task ThePruneSweep_DropsEntriesOlderThanAYear_OnceAnHour()
    {
        var repository = new InMemoryWorkspaceActivityRepository();
        var clock = new TestClock { Now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero) };
        var workspace = Guid.NewGuid();
        foreach (var days in new[] { 400, 366, 364, 1 })
            await repository.AddAsync(WorkspaceActivity.Create(workspace, WorkspaceActions.LinkCreated, clock.GetUtcNow().UtcDateTime.AddDays(-days), null));
        var sweep = new WorkspaceActivityPruneSweep(repository, new WorkspaceActivityPruneClock(), clock,
            NullLogger<WorkspaceActivityPruneSweep>.Instance);

        await sweep.SweepAsync(default);
        repository.Entries.Should().HaveCount(2);

        await repository.AddAsync(WorkspaceActivity.Create(workspace, WorkspaceActions.LinkCreated, clock.GetUtcNow().UtcDateTime.AddDays(-500), null));
        clock.Now = clock.Now.Value.AddMinutes(30);
        await sweep.SweepAsync(default);
        repository.Entries.Should().HaveCount(3, "it waits an hour between runs");
        clock.Now = clock.Now.Value.AddMinutes(31);
        await sweep.SweepAsync(default);
        repository.Entries.Should().HaveCount(2);
    }
}
