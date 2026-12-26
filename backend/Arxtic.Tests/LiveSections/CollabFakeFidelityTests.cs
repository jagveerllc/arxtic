using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// Pins <see cref="LiveCollabClient"/> to what the real doc-core does (CONTRACTS C3, C11), from
/// <c>Fixtures/doc-core-suggest-patch.json</c>: a suggest-mode patch of an in-place replace and two inserts, then a
/// partial accept, run on packages/doc-core's build. The projection is the accepted view (pending inserts are only in
/// <c>suggestions[].blocks</c>), <c>editBlocks</c> names each edit's blocks and <c>resolvedBlocks</c> what a resolve did.
/// To regenerate it: build packages/doc-core, then <c>node Fixtures/make-fixture.mjs ../../packages/doc-core &gt;
/// Fixtures/doc-core-suggest-patch.json</c> from this project's folder. <c>Fixtures/doc-core-large-deletion.json</c>
/// (<c>make-deletion-fixture.mjs</c>, the same way) holds direct patches with what doc-core's <c>sectionDeletion</c>, the
/// collab service's measure (C7 <c>large-deletion</c>), says each removes.
/// </summary>
public sealed class CollabFakeFidelityTests
{
    private static readonly Guid Section = Guid.Parse("7d1c0a52-5b0e-4a51-9a39-0c6f7c0f2a11");
    private static readonly Guid SuggestionId = Guid.Parse("a6f0b9a6-1111-4c3a-8d7e-000000000001");

    [Fact]
    public void TheFixture_IsDocCoresAcceptedView()
    {
        var fixture = Fixture();
        var editBlocks = fixture.GetProperty("editBlocks").EnumerateArray().Select(e => e.EnumerateArray().Select(b => b.GetString()!).ToList()).ToList();
        var blocks = fixture.GetProperty("projection").GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("id").GetString()).ToList();
        var listing = fixture.GetProperty("projection").GetProperty("suggestions")[0].GetProperty("blocks").EnumerateArray().Select(b => b.GetString()).ToList();
        var before = fixture.GetProperty("blocksBefore").EnumerateArray().Select(b => b.GetString()!).ToList();

        editBlocks[0].Should().Equal([before[0]], "an in-place replace names its target");
        foreach (var inserted in editBlocks.Skip(1).SelectMany(b => b))
        {
            blocks.Should().NotContain(inserted, "a pending insert isn't in the accepted view's blocks");
            listing.Should().Contain(inserted);
        }
        fixture.GetProperty("acceptOne").GetProperty("resolvedBlocks").EnumerateArray().Select(b => b.GetString())
            .Should().Equal(editBlocks[2]);
    }

    [Fact]
    public async Task TheFake_DoesWhatDocCoreDoes()
    {
        var fixture = Fixture();
        var collab = new LiveCollabClient();
        var document = Guid.NewGuid();
        collab.Seed(document, "# Brief", $"[section:{Section}]", "Starter is $12.", "Pro is $30.", "[/section]");
        var (starter, pro) = (collab.BlockIds(document, Section)[0], collab.BlockIds(document, Section)[1]);

        var result = await collab.PatchAsync(document, new CollabPatchRequest(Section, SuggestionId, CollabPatchMode.Suggest,
        [
            new CollabPatchEdit("replace", starter, "Starter is $15.", LiveCollabClient.Hash("Starter is $12.")),
            new CollabPatchEdit("insert_after", starter, "Team is $50."),
            new CollabPatchEdit("insert_after", pro, "Scale is $90.")
        ]));

        result.Applied.Should().Equal(fixture.GetProperty("applied").EnumerateArray().Select(a => a.GetInt32()));
        result.EditBlocks.Should().NotBeNull();
        result.EditBlocks![0].Should().Equal(starter);
        var inserted = result.EditBlocks.Skip(1).SelectMany(b => b).ToList();
        inserted.Should().HaveCount(fixture.GetProperty("editBlocks").EnumerateArray().Skip(1).Sum(e => e.GetArrayLength()));
        result.Projection.BlocksOf(Section).Select(b => b.Id).Should().Equal([starter, pro], "the accepted view, as doc-core's");
        result.Projection.Sections.Single().Blocks.Should().Equal(starter, pro);
        result.Projection.Suggestions.Single().Blocks.Should().BeEquivalentTo([starter, .. inserted]);

        var accepted = await collab.ResolveSuggestionAsync(document, SuggestionId,
            new CollabResolveRequest(CollabResolveAction.Accept, [result.EditBlocks[2][0]], Guid.NewGuid()));
        accepted.ResolvedBlocks.Should().Equal(result.EditBlocks[2]);
        accepted.RemainingBlocks.Should().BeEquivalentTo([starter, result.EditBlocks[1][0]]);
    }

    [Fact]
    public async Task TheFake_RefusesTheDirectPatchesDocCoreFindsRemoveTooMuch()
    {
        var fixture = Fixture("doc-core-large-deletion.json");
        var section = fixture.GetProperty("section").GetGuid();
        var share = fixture.GetProperty("maxDeletionShare").GetDouble();
        var cases = fixture.GetProperty("cases").EnumerateArray().ToList();
        cases.Should().HaveCountGreaterThan(10);
        foreach (var c in cases)
        {
            var name = c.GetProperty("name").GetString();
            var blocks = c.GetProperty("blocks").EnumerateArray().Select(b => b.GetString()!).ToList();
            var (removed, total) = (c.GetProperty("removed").GetInt32(), c.GetProperty("total").GetInt32());
            var collab = new LiveCollabClient();
            var document = Guid.NewGuid();
            collab.Seed(document, ["# Brief", $"[section:{section}]", .. blocks, "[/section]"]);
            var ids = collab.BlockIds(document, section);
            var edits = c.GetProperty("edits").EnumerateArray().Select(e =>
            {
                var index = e.GetProperty("index").GetInt32();
                var op = e.GetProperty("op").GetString()!;
                return new CollabPatchEdit(op, ids[index], op == "delete" ? null : e.GetProperty("markdown").GetString(), LiveCollabClient.Hash(blocks[index]));
            }).ToList();
            var request = new CollabPatchRequest(section, Guid.NewGuid(), CollabPatchMode.Direct, edits, MaxDeletionShare: share) { SupersedeIds = [] };

            if ((double)removed / total > share)
            {
                var refusal = (await FluentActions.Invoking(() => collab.PatchAsync(document, request)).Should().ThrowAsync<CollabRequestException>(name)).Which;
                refusal.IsLargeDeletion.Should().BeTrue(name);
                refusal.Detail.Should().Contain($"remove {removed} of the section's {total} words", name);
                collab.MarkdownOf(document, section).Should().Be(string.Join("\n", blocks), name);
            }
            else
            {
                var applied = await collab.PatchAsync(document, request);
                applied.Applied.Should().HaveCount(edits.Count, name);
                applied.Deletion.Should().Be(new CollabDeletion(removed, total), $"{name}: deletion counts as doc-core's sectionDeletion (C25.3)");
            }
        }
    }

    private static JsonElement Fixture(string name = "doc-core-suggest-patch.json") =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", name))).RootElement;
}
