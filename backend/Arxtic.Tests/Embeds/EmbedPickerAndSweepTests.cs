using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Embeds;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Embeds;

/// <summary>
/// The picker (CONTRACTS C42.6 <c>sections?q=&amp;exclude=</c>), <c>embedded-in</c>, and <c>EmbedSweep</c> keeping
/// <c>section_embeds</c> in step with the hosts' projections (C42.4), in memory; the SQL is in
/// <see cref="PostgresEmbedTests"/>. Also the setting's bounds.
/// </summary>
public sealed class EmbedPickerAndSweepTests : IAsyncLifetime
{
    private EmbedHarness _e = null!;

    public Task InitializeAsync()
    {
        _e = new EmbedHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _e.DisposeAsync();

    private async Task<List<JsonElement>> PickAsync(Arxtic.Domain.Users.User user, string query)
    {
        var response = await _e.H.As(user).GetAsync(_e.H.Url($"sections{query}"));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    [Fact]
    public async Task ThePicker_OffersAttachedSectionsOfTheWorkspace_ByTitleOrDocument_WithoutTheHostsOwn()
    {
        var trashed = _e.H.AddDocument(_e.H.Acme, _e.H.Roadmap, _e.H.Owner, "Old pricing");
        _e.AddSection(trashed, "Old plans", null);
        trashed.MoveToTrash(DateTime.UtcNow);
        var detached = _e.AddSection(_e.Source, "Detached plans", null);
        detached.Detach(DateTime.UtcNow);
        await EmbedAccessMatrixTests.SweepAsync(_e);

        var all = await PickAsync(_e.H.Member, $"?q=plans&exclude={_e.Host.Id}");
        all.Select(s => s.GetProperty("title").GetString()).Should().Equal("Plans");
        var plans = all.Single();
        plans.GetProperty("sectionId").GetGuid().Should().Be(_e.Section.Id);
        plans.GetProperty("documentId").GetGuid().Should().Be(_e.Source.Id);
        plans.GetProperty("documentTitle").GetString().Should().Be("Pricing source");
        plans.GetProperty("mode").GetString().Should().Be("KeepCurrent");
        plans.GetProperty("embeddedIn").GetInt32().Should().Be(1, "B shows it, as the sweep found");
        plans.EnumerateObject().Select(p => p.Name).Should().NotContain(["instruction", "inputs", "sources"]);

        (await PickAsync(_e.H.Viewer, "?q=PRICING")).Select(s => s.GetProperty("title").GetString()).Should().Equal("Plans");
        (await PickAsync(_e.H.Member, "?q=plans")).Select(s => s.GetProperty("title").GetString()).Should().BeEquivalentTo(["Plans", "Our plans"],
            "without exclude, the host's own sections too");
        (await PickAsync(_e.H.Member, "?q=%25")).Should().BeEmpty("a wildcard is text");
        (await PickAsync(_e.H.Member, "")).Should().HaveCount(2);
        (await PickAsync(_e.H.Member, "?q=their")).Should().BeEmpty("another workspace's sections are never offered");
    }

    [Fact]
    public async Task ThePicker_IsForMembersOnly_AndBoundsItsQuery()
    {
        (await _e.H.As(_e.GuestOnBoth).GetAsync(_e.H.Url("sections?q=plans"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _e.H.As(_e.H.Outsider).GetAsync(_e.H.Url("sections?q=plans"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _e.H.Anonymous().GetAsync(_e.H.Url("sections?q=plans"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _e.H.As(_e.H.Member).GetAsync(_e.H.Url($"sections?q={new string('x', 201)}"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task EmbeddedIn_ListsTheHostsOutsideTheTrash_InTheSectionsWorkspace()
    {
        var second = _e.H.AddDocument(_e.H.Acme, _e.H.Roadmap, _e.H.Owner, "Board memo");
        _e.SetProjection(second, "hash-memo", _e.Section.Id, _e.Section.Id);
        var trashed = _e.H.AddDocument(_e.H.Acme, _e.H.Roadmap, _e.H.Owner, "Old memo");
        _e.SetProjection(trashed, "hash-old", _e.Section.Id);
        trashed.MoveToTrash(DateTime.UtcNow);
        _e.SetProjection(_e.H.Foreign, "hash-foreign", _e.Section.Id);
        await EmbedAccessMatrixTests.SweepAsync(_e);

        var hosts = await _e.H.As(_e.H.Viewer).GetFromJsonAsync<JsonElement>(_e.H.Url($"sections/{_e.Section.Id}/embedded-in"));
        hosts.GetProperty("documents").EnumerateArray().Select(d => (d.GetProperty("id").GetGuid(), d.GetProperty("title").GetString()))
            .Should().Equal([(second.Id, "Board memo"), (_e.Host.Id, "Competitor brief")], "each host once; not the trash, not another workspace");

        (await _e.H.As(_e.H.Owner).GetAsync(_e.H.Url($"sections/{_e.ForeignSection.Id}/embedded-in"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _e.H.As(_e.GuestOnBoth).GetAsync(_e.H.Url($"sections/{_e.Section.Id}/embedded-in"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TheSweep_MakesTheRowsMatchTheProjections_AndRemembersADeletedSectionsDocument()
    {
        _e.SetProjection(_e.H.Foreign, "hash-foreign", _e.Section.Id);
        await EmbedAccessMatrixTests.SweepAsync(_e);

        var row = _e.Embeds.Rows.Should().ContainSingle(r => r.DocumentId == _e.Host.Id).Subject;
        (row.BlockId, row.SectionId, row.WorkspaceId, row.SourceDocumentId).Should().Be(("e0", _e.Section.Id, _e.H.Acme.Id, _e.Source.Id));
        _e.Embeds.Rows.Single(r => r.DocumentId == _e.H.Foreign.Id).SourceDocumentId.Should().BeNull("a section of another workspace is never its source");
        _e.Embeds.Cursors.Should().ContainKey(EmbedSweep.CursorName);

        // Deleted: the row keeps its document. Then the embed leaves B: the row goes.
        _e.H.Store.Sections.Remove(_e.Section);
        _e.SetProjection(_e.Host, "hash-b2", _e.Section.Id);
        await EmbedAccessMatrixTests.SweepAsync(_e);
        _e.Embeds.Rows.Single(r => r.DocumentId == _e.Host.Id).SourceDocumentId.Should().Be(_e.Source.Id);

        _e.SetProjection(_e.Host, "hash-b3");
        await EmbedAccessMatrixTests.SweepAsync(_e);
        _e.Embeds.Rows.Should().NotContain(r => r.DocumentId == _e.Host.Id);
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(300, true)]
    [InlineData(301, false)]
    public void PollSeconds_Is10To300(int seconds, bool valid) =>
        new EmbedsOptionsValidator().Validate(null, new EmbedsOptions { PollSeconds = seconds }).Succeeded.Should().Be(valid);

    [Fact]
    public async Task PollSeconds_IsWhatTheAnswerSays()
    {
        await using var e = new EmbedHarness(new Dictionary<string, string?> { ["Embeds:PollSeconds"] = "10" });
        (await EmbedHarness.ViewAsync(await e.GetEmbedAsync(e.H.Owner, e.Section.Id))).GetProperty("pollSeconds").GetInt32().Should().Be(10);
    }
}
