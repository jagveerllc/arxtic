using System.Text.Json;
using Arxtic.Domain.Documents;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>The projection read model parses CONTRACTS C5 version 1 and refuses anything else.</summary>
public class ProjectionTests
{
    private static readonly Guid Section = Guid.Parse("6f1c2b8e-1d0a-4b8e-9a6c-2f4d5e6a7b8c");
    private static readonly Guid Suggestion = Guid.Parse("0b9d7c1e-3a2f-4e5d-8c7b-6a5f4e3d2c1b");

    private static readonly string Sample = $$"""
        {
          "v": 1,
          "stateHash": "9f2c",
          "outline": [{ "block": "h1", "level": 2, "text": "Pricing" }],
          "sections": [{ "sectionId": "{{Section}}", "block": "ls1", "blocks": ["p2", "t3"] }],
          "blocks": [
            { "id": "h1", "type": "heading", "sectionId": null, "text": "Pricing", "markdown": "## Pricing", "hash": "a1", "pendingSuggestionIds": [] },
            { "id": "p2", "type": "paragraph", "sectionId": "{{Section}}", "text": "Starter $12", "markdown": "Starter $12", "hash": "b2",
              "pendingSuggestionIds": ["{{Suggestion}}"] },
            { "id": "t3", "type": "table", "sectionId": "{{Section}}", "text": "Pro $30", "markdown": "| Pro | $30 |", "hash": "c3", "pendingSuggestionIds": [] }
          ],
          "suggestions": [{ "id": "{{Suggestion}}", "blocks": ["p2"] }],
          "duplicateSectionIds": [],
          "wordCount": 6,
          "somethingNew": { "ignored": true }
        }
        """;

    [Fact]
    public void Parse_ReadsThreadsMentionsAndFiles_AndTheirAbsenceIsNone()
    {
        var thread = Guid.NewGuid();
        var person = Guid.NewGuid();
        var file = Guid.NewGuid();
        var other = Guid.NewGuid();
        var json = Sample.Replace("\"wordCount\": 6,", $$"""
            "wordCount": 6,
            "threads": [{ "threadId": "{{thread}}", "blocks": ["p2"], "quote": "Starter" }, { "threadId": "nope", "blocks": [], "quote": "" }],
            "mentions": [{ "id": "{{person}}", "block": "h1" }, { "id": 7, "block": "h1" }],
            "files": ["{{file}}", { "id": "{{other}}" }, { "fileId": "{{file}}" }, "not-a-uuid"],
            """);

        var projection = Projection.Parse(json);

        var anchored = projection.Threads.Should().ContainSingle().Subject;
        (anchored.ThreadId, anchored.Quote).Should().Be((thread, "Starter"));
        anchored.Blocks.Should().Equal("p2");
        projection.Mentions.Should().Equal(new ProjectionMention(person, "h1"));
        projection.Files.Should().Equal(file, other);
        projection.Skipped.Should().HaveCount(3, "a bad thread id, mention id and file id are left out and listed");

        var older = Projection.Parse(Sample);
        (older.Threads.Count, older.Mentions.Count, older.Files.Count).Should().Be((0, 0, 0));
    }

    [Fact]
    public void Parse_ReadsEveryPart()
    {
        var projection = Projection.Parse(Sample);

        projection.V.Should().Be(1);
        projection.StateHash.Should().Be("9f2c");
        projection.WordCount.Should().Be(6);
        projection.Outline.Should().Equal(new ProjectionOutlineItem("h1", 2, "Pricing"));
        var section = projection.Sections.Should().ContainSingle().Subject;
        section.SectionId.Should().Be(Section);
        section.Block.Should().Be("ls1");
        section.Blocks.Should().Equal("p2", "t3");
        projection.Blocks.Select(b => (b.Id, b.Type, b.SectionId)).Should().Equal(
            ("h1", "heading", (Guid?)null), ("p2", "paragraph", Section), ("t3", "table", Section));
        projection.Blocks[1].PendingSuggestionIds.Should().Equal(Suggestion);
        projection.Blocks[2].Markdown.Should().Be("| Pro | $30 |");
        projection.Suggestions.Should().ContainSingle().Which.Blocks.Should().Equal("p2");
        projection.DuplicateSectionIds.Should().BeEmpty();
    }

    [Fact]
    public void SectionHelpers_FindASectionsBlocks()
    {
        var projection = Projection.Parse(Sample);

        projection.Section(Section)!.Block.Should().Be("ls1");
        projection.Section(Guid.NewGuid()).Should().BeNull();
        projection.BlocksOf(Section).Select(b => b.Id).Should().Equal("p2", "t3");
    }

    [Fact]
    public void MissingLists_ReadAsEmpty()
    {
        var projection = Projection.Parse("""{ "v": 1, "stateHash": "x", "wordCount": 0 }""");

        projection.Outline.Should().BeEmpty();
        projection.Sections.Should().BeEmpty();
        projection.Blocks.Should().BeEmpty();
        projection.Suggestions.Should().BeEmpty();
        projection.DuplicateSectionIds.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{ "v": 2, "stateHash": "x" }""", "Unsupported projection version 2")]
    [InlineData("""{ "stateHash": "x" }""", "Unsupported projection version 0")]
    [InlineData("""[1, 2]""", "must be a JSON object")]
    [InlineData("""{ "v": 1, "sections": "not a list" }""", "Invalid projection JSON")]
    [InlineData("""{ "v": 1, """, "Invalid projection JSON")]
    public void Invalid_IsAFormatException(string json, string message)
    {
        var act = () => Projection.Parse(json);

        act.Should().Throw<FormatException>().WithMessage($"*{message}*");
    }

    /// <summary>
    /// One bad ID per place a projection holds IDs (an older or foreign writer, before doc-core's repairDoc): each
    /// entry is skipped and listed, and the rest of the document still reads.
    /// </summary>
    public const string BadIds = """
        {
          "v": 1, "stateHash": "h", "wordCount": 3,
          "sections": [
            { "sectionId": "not-a-uuid", "block": "ls1", "blocks": ["p1"] },
            { "sectionId": 42, "block": "ls2", "blocks": [] },
            { "block": "ls3", "blocks": [] },
            { "sectionId": "6f1c2b8e-1d0a-4b8e-9a6c-2f4d5e6a7b8c", "block": "ls4", "blocks": ["p2"] }
          ],
          "blocks": [
            { "id": "p1", "type": "paragraph", "sectionId": "ls-1", "text": "a", "markdown": "a", "hash": "x", "pendingSuggestionIds": ["nope", "0b9d7c1e-3a2f-4e5d-8c7b-6a5f4e3d2c1b", null] },
            { "id": "p2", "type": "paragraph", "sectionId": "6f1c2b8e-1d0a-4b8e-9a6c-2f4d5e6a7b8c", "text": "b", "markdown": "b", "hash": "y", "pendingSuggestionIds": [] },
            { "id": "p3", "type": "paragraph", "sectionId": null, "text": "c", "markdown": "c", "hash": "z" }
          ],
          "suggestions": [
            { "id": "sugg-1", "blocks": ["p1"] },
            { "id": "0b9d7c1e-3a2f-4e5d-8c7b-6a5f4e3d2c1b", "blocks": ["p1"] }
          ],
          "duplicateSectionIds": ["dup", "6f1c2b8e-1d0a-4b8e-9a6c-2f4d5e6a7b8c"],
          "duplicateBlockIds": ["p9"]
        }
        """;

    [Fact]
    public void BadIds_AreSkipped_AndTheRestReads()
    {
        var projection = Projection.Parse(BadIds);

        projection.Sections.Should().ContainSingle().Which.Block.Should().Be("ls4");
        projection.Blocks.Select(b => b.Id).Should().Equal("p1", "p2", "p3");
        projection.Blocks[0].SectionId.Should().BeNull("its section's ID isn't a UUID");
        projection.Blocks[0].PendingSuggestionIds.Should().Equal(Suggestion);
        projection.Blocks[1].SectionId.Should().Be(Section);
        projection.Blocks[2].SectionId.Should().BeNull();
        projection.Suggestions.Should().ContainSingle().Which.Id.Should().Be(Suggestion);
        projection.DuplicateSectionIds.Should().Equal(Section);
        projection.DuplicateBlockIds.Should().Equal("p9");
        projection.Skipped.Should().Equal(
            "sections[0].sectionId \"not-a-uuid\"",
            "sections[1].sectionId 42",
            "sections[2].sectionId missing",
            "blocks[0].sectionId \"ls-1\"",
            "blocks[0].pendingSuggestionIds[0] \"nope\"",
            "blocks[0].pendingSuggestionIds[2] null",
            "suggestions[0].id \"sugg-1\"",
            "duplicateSectionIds[0] \"dup\"");
    }

    [Fact]
    public void AGoodProjection_SkipsNothing() => Projection.Parse(Sample).Skipped.Should().BeEmpty();

    [Fact]
    public void FromJson_ReadsAnElement()
    {
        using var document = JsonDocument.Parse(Sample);

        Projection.FromJson(document.RootElement).Blocks.Should().HaveCount(3);
    }
}
