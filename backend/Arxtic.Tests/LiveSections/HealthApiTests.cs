using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// The health page's list (CONTRACTS C12): sources that can't be read with the sections that read them, sections that
/// need someone, and documents that nobody looks after. Only for people who can edit.
/// </summary>
public sealed class HealthApiTests : IAsyncLifetime
{
    private LiveSectionsApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new LiveSectionsApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task ASourceThatCantBeRead_IsListedOnce_WithTheSectionsThatReadIt()
    {
        var broken = _h.AddSource("Acme pricing");
        broken.RecordCheck(DateTime.UtcNow, "The page wants people to sign in.", changed: false, TimeSpan.FromDays(1));
        _h.AddSource("Read once").RecordCheck(DateTime.UtcNow, null, changed: true, TimeSpan.FromDays(1));
        var doc = await _h.CreateDocumentAsync();
        var section = await SectionAsync(doc, broken.Id);

        var health = await HealthAsync();

        var source = health.GetProperty("sources").EnumerateArray().Should().ContainSingle().Subject;
        (source.GetProperty("id").GetGuid(), source.GetProperty("name").GetString(), source.GetProperty("reason").GetString())
            .Should().Be((broken.Id, "Acme pricing", "The page wants people to sign in."));
        source.GetProperty("type").GetString().Should().Be("WebPage");
        source.GetProperty("lastReadAt").ValueKind.Should().Be(JsonValueKind.Null);
        var reader = source.GetProperty("readBy").EnumerateArray().Should().ContainSingle().Subject;
        (reader.GetProperty("document").GetProperty("id").GetGuid(), reader.GetProperty("section").GetProperty("id").GetGuid()).Should().Be((doc, section));
        health.GetProperty("sections").GetArrayLength().Should().Be(0, "the source is what needs fixing");
    }

    [Fact]
    public async Task SectionsThatNeedSomeone_AreListedWithTheirState_AndOnesInOrderArent()
    {
        var source = _h.AddSource();
        source.RecordCheck(DateTime.UtcNow, null, changed: true, TimeSpan.FromDays(1));
        var deleted = _h.AddSource("Deleted page");
        var doc = await _h.CreateDocumentAsync("One\nTwo\nThree\nFour\nFive");
        var fine = await SectionAsync(doc, source.Id);
        var stale = await SectionAsync(doc, source.Id);
        var failing = await SectionAsync(doc, source.Id);
        var gone = await SectionAsync(doc, deleted.Id);
        var paused = await SectionAsync(doc, deleted.Id);
        var trashed = await SectionAsync(await _h.CreateDocumentAsync(), deleted.Id);
        Section(stale).MarkStale("Pricing page changed.", "hash", DateTime.UtcNow);
        Section(failing).FailRun("The model's answer couldn't be used.", final: true, DateTime.UtcNow);
        Section(paused).Pause(DateTime.UtcNow);
        _h.Documents.Documents.Single(d => d.Id == Section(trashed).DocumentId).MoveToTrash(DateTime.UtcNow);
        _h.Sources.Sources.Remove(deleted);

        var problems = (await HealthAsync()).GetProperty("sections").EnumerateArray()
            .ToDictionary(p => p.GetProperty("section").GetProperty("id").GetGuid(), p => (p.GetProperty("state").GetString(), p.GetProperty("reason").GetString()));

        problems.Should().NotContainKeys(fine, paused, trashed);
        problems[stale].Should().Be(("Stale", "Pricing page changed."));
        problems[failing].Should().Be(("Failing", "The model's answer couldn't be used."));
        problems[gone].Should().Be(("CannotCheck", "A source it read was deleted."));
        problems.Should().HaveCount(3);
    }

    /// <summary>A review waits in one place only: the sections that read the text say so, and aren't one more problem.</summary>
    [Fact]
    public async Task ASectionThatReadsAnUnreviewedOne_WaitsForIt_AlsoThroughAnother()
    {
        var source = _h.AddSource();
        source.RecordCheck(DateTime.UtcNow, null, changed: true, TimeSpan.FromDays(1));
        var doc = await _h.CreateDocumentAsync("One\nTwo\nThree");
        var prices = await SectionAsync(doc, source.Id);
        var comparison = await ReaderAsync("Comparison", prices);
        var summary = await ReaderAsync("Summary", comparison);
        async Task<(string?, string?)> StateOf(Guid section)
        {
            var body = await _h.As(_h.Member).GetFromJsonAsync<JsonElement>(_h.Url($"sections/{section}"));
            return (body.GetProperty("state").GetString(), body.GetProperty("stateReason").GetString());
        }
        (await StateOf(summary)).Should().Be(("UpToDate", null));

        Section(prices).SetPendingSuggestions(1);

        (await StateOf(comparison)).Should().Be(("WaitingOnInput", "It reads Pricing, which waits for someone to review an update."));
        (await StateOf(summary)).Should().Be(("WaitingOnInput", "It reads Comparison, which waits for someone to review an update."));
        (await HealthAsync()).GetProperty("sections").GetArrayLength().Should().Be(0);
        Section(prices).SetPendingSuggestions(0);
        (await StateOf(summary)).Should().Be(("UpToDate", null));

        async Task<Guid> ReaderAsync(string title, Guid upstream) =>
            (await _h.CreateSectionAsync(doc, new
            {
                title,
                mode = "Watch",
                inputs = new[] { new { kind = "Section", sectionId = upstream } },
                placement = new { wrapBlocks = new[] { _h.Collab.BlockIds(doc)[^1] } }
            })).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task DocumentsWithLiveSectionsNobodyReviews_AndOverdueOnes_AreListed()
    {
        var source = _h.AddSource();
        var unreviewed = await _h.CreateDocumentAsync();
        await SectionAsync(unreviewed, source.Id);
        var reviewed = await _h.CreateDocumentAsync();
        await SectionAsync(reviewed, source.Id);
        await OwnAsync(reviewed, since: DateTime.UtcNow);
        var overdue = await _h.CreateDocumentAsync();
        await OwnAsync(overdue, since: DateTime.UtcNow.AddDays(-30));
        await _h.CreateDocumentAsync(); // Nothing in it changes by itself.

        var documents = (await HealthAsync()).GetProperty("documents").EnumerateArray().ToList();

        documents.Select(d => d.GetProperty("id").GetGuid()).Should().Equal(overdue, unreviewed);
        documents[0].GetProperty("review").GetProperty("state").GetString().Should().Be("Overdue");
        documents[1].GetProperty("review").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task AViewer_AndSomeoneFromAnotherWorkspace_CantReadIt()
    {
        (await _h.As(_h.Viewer).GetAsync(_h.Url("health"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Outsider).GetAsync(_h.Url("health"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private Arxtic.Domain.LiveSections.LiveSection Section(Guid id) => _h.Store.Sections.Single(s => s.Id == id);

    /// <summary>A live section around the first block that is in none.</summary>
    private async Task<Guid> SectionAsync(Guid document, Guid source)
    {
        var section = await _h.CreateSectionAsync(document, new
        {
            title = "Pricing",
            mode = "Watch",
            inputs = new[] { new { kind = "Source", sourceId = source } },
            placement = new { wrapBlocks = new[] { _h.Collab.BlockIds(document)[0] } }
        });
        return section.GetProperty("id").GetGuid();
    }

    private async Task OwnAsync(Guid document, DateTime since)
    {
        var review = new DocumentReview(document, _h.Acme.Id, since);
        review.Assign(_h.Member.Id, null, since);
        await _h.Factory.Services.GetRequiredService<IDocumentReviewRepository>().AddAsync(review);
    }

    private async Task<JsonElement> HealthAsync()
    {
        var response = await _h.As(_h.Member).GetAsync(_h.Url("health"));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
