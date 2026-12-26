using System.Text.Json;
using Arxtic.Application.Documents.Versions;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>The accepted view of stored document JSON (CONTRACTS C3), as Viewers get a version.</summary>
public class AcceptedContentTests
{
    private const string Ai = "9a8b7c6d-5e4f-4a3b-8c1d-0e9f8a7b6c5d";
    private const string Section = "7f0e7a3e-1111-4111-8111-111111111111";

    private static JsonElement Accepted(string content) =>
        AcceptedContent.Of(JsonDocument.Parse("""{"type":"doc","content":[""" + content + "]}").RootElement);

    /// <summary>JSON written with <c>@ai</c> for the suggestion's ID.</summary>
    private static string Json(string json) => json.Replace("@ai", Ai, StringComparison.Ordinal);

    private static string Text(string text, string? mark = null) => mark is null
        ? """{"type":"text","text":"@text"}""".Replace("@text", text, StringComparison.Ordinal)
        : Json("""{"type":"text","text":"@text","marks":[{"type":"bold"},{"type":"@mark","attrs":{"suggestionId":"@ai"}}]}""")
            .Replace("@text", text, StringComparison.Ordinal).Replace("@mark", mark, StringComparison.Ordinal);

    private static string Block(string type, string content, string? op = null) =>
        (op is null
            ? """{"type":"@type","attrs":{"id":"x"},"content":["""
            : Json("""{"type":"@type","attrs":{"id":"x","suggestion":{"id":"@ai","op":"@op"}},"content":[""").Replace("@op", op, StringComparison.Ordinal))
        .Replace("@type", type, StringComparison.Ordinal) + content + "]}";

    [Fact]
    public void PendingInsertions_AreDropped_AndPendingDeletions_KeptWithoutTheirMarks()
    {
        var doc = Accepted(Block("paragraph", $"{Text("Price: ")},{Text("$12", "suggestionDelete")},{Text("$15", "suggestionInsert")}"));

        var paragraph = doc.GetProperty("content")[0];
        paragraph.GetProperty("content").EnumerateArray().Select(t => t.GetProperty("text").GetString()).Should().Equal("Price: ", "$12");
        paragraph.GetProperty("content")[1].GetProperty("marks").EnumerateArray().Select(m => m.GetProperty("type").GetString())
            .Should().Equal(["bold"], "other marks stay");
        doc.GetProperty("type").GetString().Should().Be("doc");
    }

    [Fact]
    public void BlocksASuggestionInserts_AreDropped_AndThoseItDeletes_StayUnmarked()
    {
        var doc = Accepted($"{Block("paragraph", Text("New"), "insert")},{Block("paragraph", Text("Old"), "delete")}");

        var block = doc.GetProperty("content").EnumerateArray().Should().ContainSingle().Subject;
        block.GetProperty("content")[0].GetProperty("text").GetString().Should().Be("Old");
        block.GetProperty("attrs").GetProperty("suggestion").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void ListItemsAndRows_WhollyInserted_AreDropped()
    {
        var item = (string text, string? mark) => Block("listItem", Block("paragraph", Text(text, mark)));
        var row = (string text, string? mark) => Block("tableRow", Block("tableCell", Block("paragraph", Text(text, mark))));

        var doc = Accepted($"{Block("bulletList", $"{item("Kept", null)},{item("Added", "suggestionInsert")}")}," +
                           $"{Block("table", $"{row("Kept", null)},{row("Added", "suggestionInsert")}")}");

        doc.GetRawText().Should().NotContain("Added");
        doc.GetProperty("content")[0].GetProperty("content").GetArrayLength().Should().Be(1);
        doc.GetProperty("content")[1].GetProperty("content").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public void InlineAtoms_ASuggestionInserts_AreDropped()
    {
        var mention = Json("""{"type":"mention","attrs":{"kind":"user","id":"u1","label":"Olga","suggestion":{"id":"@ai","op":"insert"}}}""");
        var removed = Json("""{"type":"hardBreak","attrs":{"suggestion":{"id":"@ai","op":"delete"}}}""");

        var doc = Accepted(Block("paragraph", $"{Text("Hi ")},{mention},{removed}"));

        var inline = doc.GetProperty("content")[0].GetProperty("content");
        inline.EnumerateArray().Select(n => n.GetProperty("type").GetString()).Should().Equal("text", "hardBreak");
        inline[1].GetProperty("attrs").GetProperty("suggestion").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void AContainerLeftEmpty_GetsAParagraph_AndAnEmptyDocumentToo()
    {
        var quote = Accepted(Block("blockquote", Block("paragraph", Text("Added"), "insert")));
        quote.GetProperty("content")[0].GetProperty("content").EnumerateArray().Select(n => n.GetProperty("type").GetString())
            .Should().Equal("paragraph");

        var empty = Accepted(Block("paragraph", Text("Added"), "insert"));
        empty.GetProperty("content").EnumerateArray().Select(n => n.GetProperty("type").GetString()).Should().Equal("paragraph");
    }

    [Fact]
    public void SectionsKeepTheirBlocks_AndASectionWhoseIdIsntAUuid_GivesThemUp()
    {
        var real = """{"type":"liveSection","attrs":{"id":"s","sectionId":"@section"},"content":[""".Replace("@section", Section, StringComparison.Ordinal) +
                   $"{Block("paragraph", Text("In a section"))},{Block("paragraph", Text("Added"), "insert")}]}}";
        var fake = """{"type":"liveSection","attrs":{"id":"f","sectionId":"not-a-uuid"},"content":[""" + Block("paragraph", Text("Loose")) + "]}";

        var doc = Accepted($"{real},{fake}");

        doc.GetProperty("content").EnumerateArray().Select(n => n.GetProperty("type").GetString()).Should().Equal("liveSection", "paragraph");
        doc.GetProperty("content")[0].GetProperty("content").GetArrayLength().Should().Be(1);
        doc.GetRawText().Should().NotContain("Added");
    }

    [Fact]
    public void ASuggestionAttributeWithoutAUuid_IsNotASuggestion()
    {
        var doc = Accepted("""{"type":"paragraph","attrs":{"id":"x","suggestion":{"id":"nope","op":"insert"}},"content":[{"type":"text","text":"Shown"}]}""");

        doc.GetProperty("content")[0].GetProperty("content")[0].GetProperty("text").GetString().Should().Be("Shown",
            "doc-core's repair drops it, so editors show the block as plain text too");
    }
}
