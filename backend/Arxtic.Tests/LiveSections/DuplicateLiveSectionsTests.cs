using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// The live sections of a duplicated document (CONTRACTS C12): each section the accepted text holds is recreated with
/// the same settings and inputs, asking first, an upstream input pointing at the copy of a section copied with it, and
/// what it last read; its Add new items entries come along; a node without a section is left as plain blocks; the
/// <c>live_sections</c> limit counts the copies.
/// </summary>
public sealed class DuplicateLiveSectionsTests : IAsyncLifetime
{
    private LiveSectionsApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new LiveSectionsApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task TheCopysSections_KeepTheirSettingsAndInputs_AskFirst_AndReadTheCopiesOfTheirUpstreamSections()
    {
        var doc = await _h.CreateDocumentAsync("# Pricing\nStarter is $12\nPro is $30\nNotes");
        var blocks = _h.Collab.BlockIds(doc);
        var source = _h.AddSource();
        var prices = await SectionAsync(doc, new
        {
            instruction = "Plans and prices",
            rhythm = new { kind = "Daily", time = "09:00", timezone = "Europe/Paris" },
            inputs = new[] { new { kind = "Source", sourceId = source.Id } },
            placement = new { wrapBlocks = blocks.Take(2) }
        });
        var compare = await SectionAsync(doc, new
        {
            title = "Compare", mode = "Watch", inputs = new[] { new { kind = "Section", sectionId = prices } },
            placement = new { wrapBlocks = blocks.Skip(3) }
        });
        var original = _h.Store.Sections.Single(s => s.Id == prices);
        original.StartRun(DateTime.UtcNow);
        original.CompleteRun("inputs-hash", changed: true, DateTime.UtcNow);
        var jobsBefore = _h.Jobs.Jobs.Count;

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/duplicate"), new { title = "Pricing copy" });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var copyId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var copies = _h.Store.Sections.Where(s => s.DocumentId == copyId).ToList();
        copies.Should().HaveCount(2);
        var copiedPrices = copies.Single(s => s.Title == "Pricing");
        copiedPrices.Id.Should().NotBe(prices);
        copiedPrices.Instruction.Should().Be("Plans and prices");
        copiedPrices.Mode.Should().Be(LiveSectionMode.KeepCurrent);
        copiedPrices.Changes.Should().Be(ChangesMode.AskFirst);
        copiedPrices.Rhythm.Should().Be(original.Rhythm);
        copiedPrices.CreatedByUserId.Should().Be(_h.Member.Id);
        copiedPrices.PlacedAt.Should().NotBeNull();
        copiedPrices.Inputs.Should().ContainSingle().Which.TargetId.Should().Be(source.Id);
        copiedPrices.LastInputsHash.Should().Be("inputs-hash", "unchanged inputs cost the copy no run");
        copiedPrices.InputsChangedAt.Should().BeNull();
        var copiedCompare = copies.Single(s => s.Title == "Compare");
        copiedCompare.Mode.Should().Be(LiveSectionMode.Watch);
        var upstream = copiedCompare.Inputs.Should().ContainSingle().Subject;
        upstream.Kind.Should().Be(SectionInputKind.Section);
        upstream.TargetId.Should().Be(copiedPrices.Id);

        _h.Collab.BlockIds(copyId, copiedPrices.Id).Should().HaveCount(2);
        _h.Collab.BlockIds(copyId, copiedCompare.Id).Should().HaveCount(1);
        _h.Collab.BlockIds(copyId).Should().HaveCount(1, "the block outside the sections");
        var created = _h.Collab.Created[copyId]!.Json!.Value.GetRawText();
        created.Should().NotContain(prices.ToString()).And.NotContain(compare.ToString());
        _h.Jobs.Jobs.Should().HaveCount(jobsBefore, "the copies start where their sections are");
        _h.Store.Sections.Single(s => s.Id == prices).DocumentId.Should().Be(doc);
    }

    [Fact]
    public async Task ASectionWithWaitingSuggestions_CatchesUpInTheCopy_AndItsEntriesComeAlong()
    {
        var doc = await _h.CreateDocumentAsync("# Releases\nv1.0");
        var source = _h.AddSource("Releases");
        var releases = await SectionAsync(doc, new
        {
            title = "Releases", mode = "AddItems", inputs = new[] { new { kind = "Source", sourceId = source.Id } },
            placement = new { wrapBlocks = _h.Collab.BlockIds(doc) }
        });
        var section = _h.Store.Sections.Single();
        section.StartRun(DateTime.UtcNow);
        section.CompleteRun("inputs-hash", changed: true, DateTime.UtcNow);
        var waiting = Suggestion.ForSectionRun(Guid.NewGuid(), _h.Acme.Id, doc, releases, Guid.NewGuid(), "Releases", "Add v1.1", [], DateTime.UtcNow);
        _h.Store.Suggestions.Add(waiting);
        var now = DateTime.UtcNow;
        var inWaiting = Item(releases, source.Id, "v1.1", SectionItemState.Added, now);
        inWaiting.MarkAdded(waiting.Id, now);
        _h.Store.Items.AddRange([
            inWaiting,
            Item(releases, source.Id, "v1.0", SectionItemState.Added, now),
            Item(releases, source.Id, "v1.2", SectionItemState.Pending, now),
            Item(releases, source.Id, "v0.9", SectionItemState.Skipped, now)
        ]);

        var response = await _h.As(_h.Member).PostAsync(_h.Url($"documents/{doc}/duplicate"), null);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var copyId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var copy = _h.Store.Sections.Single(s => s.DocumentId == copyId);
        copy.LastInputsHash.Should().BeNull("its next run reaches the model");
        copy.InputsChangedAt.Should().NotBeNull();
        copy.InputsChangedBy.Should().Be(TriggerType.SourceChange);
        var items = _h.Store.Items.Where(i => i.SectionId == copy.Id).ToDictionary(i => i.ItemKey);
        items.Should().HaveCount(4);
        items["v1.1"].State.Should().Be(SectionItemState.Pending, "the copy doesn't hold the suggestion that added it");
        items["v1.1"].SuggestionId.Should().BeNull();
        items["v1.1"].AddedAt.Should().BeNull();
        items["v1.0"].State.Should().Be(SectionItemState.Added);
        items["v1.2"].State.Should().Be(SectionItemState.Pending);
        items["v0.9"].State.Should().Be(SectionItemState.Skipped);
        _h.Store.Suggestions.Should().ContainSingle("suggestions stay with the original");
        _h.Store.Items.Where(i => i.SectionId == releases).Should().HaveCount(4);
    }

    [Fact]
    public async Task ADetachedSection_IsntCopied_AndANodeWithoutASection_IsLeftAsPlainBlocks()
    {
        var doc = await _h.CreateDocumentAsync("# Pricing\nStarter is $12");
        var gone = await SectionAsync(doc, new { title = "Gone", placement = new { wrapBlocks = _h.Collab.BlockIds(doc).Take(1) } });
        _h.Collab.SetSectionPresent(doc, gone, false);
        _h.Collab.Seed(doc, "Intro", $"[section:{Guid.NewGuid()}]", "Kept text", "[/section]");

        var response = await _h.As(_h.Member).PostAsync(_h.Url($"documents/{doc}/duplicate"), null);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var copyId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        _h.Store.Sections.Where(s => s.DocumentId == copyId).Should().BeEmpty();
        var created = _h.Collab.Created[copyId]!.Json!.Value;
        created.GetRawText().Should().NotContain("liveSection").And.Contain("Kept text");
        _h.Collab.BlockIds(copyId).Should().HaveCount(2);
    }

    [Fact]
    public async Task CopiesPastTheLiveSectionsLimit_AreRefused_AndNothingIsMade()
    {
        await using var limited = new LiveSectionsApiHarness();
        TestWorkspaces.SetPlan(limited.Acme, TestWorkspaces.Limited("live_sections", 2));
        var doc = await limited.CreateDocumentAsync("# Pricing\nStarter is $12\nPro is $30");
        var blocks = limited.Collab.BlockIds(doc);
        await limited.CreateSectionAsync(doc, new { title = "One", placement = new { wrapBlocks = blocks.Take(1) } });
        await limited.CreateSectionAsync(doc, new { title = "Two", placement = new { wrapBlocks = blocks.Skip(1).Take(1) } });

        var response = await limited.As(limited.Member).PostAsync(limited.Url($"documents/{doc}/duplicate"), null);

        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("limit").GetString().Should().Be("live_sections");
        limited.Documents.Documents.Should().ContainSingle();
        limited.Store.Sections.Should().HaveCount(2);
    }

    private async Task<Guid> SectionAsync(Guid documentId, object body) =>
        (await _h.CreateSectionAsync(documentId, body)).GetProperty("id").GetGuid();

    private static LiveSectionItem Item(Guid sectionId, Guid sourceId, string key, SectionItemState state, DateTime now) =>
        new(sectionId, sourceId, key, key, $"https://example.com/{key}", null, state, now);
}
