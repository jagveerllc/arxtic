using System.Text.Json;
using Arxtic.Infrastructure.Connectors.Jira;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Connectors.Jira;

/// <summary>Atlassian Document Format read as text (CONTRACTS C39.1): each node type, the cap, and shapes it doesn't expect.</summary>
public class AtlassianDocumentTests
{
    private static string Text(string content, int max = 2000)
    {
        using var document = JsonDocument.Parse($$"""{"type":"doc","version":1,"content":[{{content}}]}""");
        return AtlassianDocument.ToText(document.RootElement, max);
    }

    private static string P(string text) => $$"""{"type":"paragraph","content":[{"type":"text","text":"{{text}}"}]}""";

    [Fact]
    public void Paragraphs_AndHeadings_AreBlocks()
    {
        Text($$"""{"type":"heading","attrs":{"level":3},"content":[{"type":"text","text":"Plan"}]},{{P("One.")}},{{P("Two.")}}""")
            .Should().Be("### Plan\n\nOne.\n\nTwo.");
    }

    [Fact]
    public void Lists_NestedLists_AndOrderedLists_KeepTheirMarkers()
    {
        var nested = $$"""{"type":"bulletList","content":[{"type":"listItem","content":[{{P("inner")}}]}]}""";
        Text($$"""
            {"type":"bulletList","content":[{"type":"listItem","content":[{{P("outer")}},{{nested}}]}]},
            {"type":"orderedList","attrs":{"order":3},"content":[{"type":"listItem","content":[{{P("third")}}]},{"type":"listItem","content":[{{P("fourth")}}]}]}
            """).Should().Be("- outer\n  - inner\n\n3. third\n4. fourth");
    }

    [Fact]
    public void Tasks_Decisions_Quotes_Rules_AndCode()
    {
        Text($$"""
            {"type":"taskList","attrs":{"localId":"t"},"content":[
              {"type":"taskItem","attrs":{"localId":"a","state":"DONE"},"content":[{"type":"text","text":"ship"}]},
              {"type":"taskItem","attrs":{"localId":"b","state":"TODO"},"content":[{"type":"text","text":"announce"}]}]},
            {"type":"decisionList","attrs":{"localId":"d"},"content":[{"type":"decisionItem","attrs":{"localId":"e","state":"DECIDED"},"content":[{"type":"text","text":"CSV first"}]}]},
            {"type":"blockquote","content":[{{P("quoted")}}]},
            {"type":"rule"},
            {"type":"codeBlock","attrs":{"language":"sql"},"content":[{"type":"text","text":"select 1;\nselect 2;"}]}
            """).Should().Be("- [x] ship\n- [ ] announce\n\n- CSV first\n\n> quoted\n\n---\n\n```\nselect 1;\nselect 2;\n```");
    }

    [Fact]
    public void Tables_AreRowsOfCells()
    {
        var cell = (string type, string text) => $$"""{"type":"{{type}}","content":[{{P(text)}}]}""";
        Text($$"""
            {"type":"table","content":[
              {"type":"tableRow","content":[{{cell("tableHeader", "Key")}},{{cell("tableHeader", "Points")}}]},
              {"type":"tableRow","content":[{{cell("tableCell", "ENG-1")}},{{cell("tableCell", "3 | 5")}}]}]}
            """).Should().Be("Key | Points\nENG-1 | 3 \\| 5");
    }

    [Fact]
    public void InlineNodes_KeepTheirVisibleText()
    {
        Text("""
            {"type":"paragraph","content":[
              {"type":"mention","attrs":{"id":"1","text":"@Ada"}},{"type":"text","text":" "},
              {"type":"emoji","attrs":{"shortName":":rocket:","text":"🚀"}},{"type":"text","text":" "},
              {"type":"emoji","attrs":{"shortName":":custom:"}},{"type":"text","text":" "},
              {"type":"status","attrs":{"text":"BLOCKED","color":"red"}},{"type":"text","text":" by "},
              {"type":"date","attrs":{"timestamp":"1767225600000"}},{"type":"text","text":", see "},
              {"type":"inlineCard","attrs":{"url":"https://example.org/spec"}},
              {"type":"hardBreak"},
              {"type":"text","text":"linked","marks":[{"type":"link","attrs":{"href":"https://example.org"}}]},
              {"type":"mediaInline","attrs":{"id":"m"}}]}
            """).Should().Be("@Ada 🚀 :custom: BLOCKED by 2026-01-01, see https://example.org/spec\nlinked");
    }

    [Fact]
    public void Media_IsLeftOut_AndPanelsExpandsAndUnknownNodes_AreReadThrough()
    {
        Text($$$"""
            {"type":"mediaSingle","content":[{"type":"media","attrs":{"id":"x","type":"file","collection":"c"}}]},
            {"type":"panel","attrs":{"panelType":"info"},"content":[{{{P("in a panel")}}}]},
            {"type":"expand","attrs":{"title":"Details"},"content":[{{{P("hidden at first")}}}]},
            {"type":"somethingNew","content":[{{{P("still read")}}}]},
            {"type":"somethingInline","content":[{"type":"text","text":"inline in an unknown block"}]},
            {"type":"blockCard","attrs":{"url":"https://example.org/card"}}
            """).Should().Be("in a panel\n\nDetails\nhidden at first\n\nstill read\n\ninline in an unknown block\n\nhttps://example.org/card");
    }

    [Fact]
    public void TheTextStops_AtTheCap()
    {
        var text = Text(string.Join(',', Enumerable.Range(0, 500).Select(i => P($"Paragraph {i} with some words in it."))), max: 2000);

        text.Length.Should().BeLessThanOrEqualTo(2000);
        text.Should().StartWith("Paragraph 0 with some words in it.");
    }

    [Theory]
    [InlineData("""{"type":"paragraph","content":"not a list"}""")]
    [InlineData("""{"type":"paragraph","content":[{"type":"text","text":5}]}""")]
    [InlineData("""{"type":"heading","attrs":{"level":"two"},"content":[]}""")]
    [InlineData("""{"type":"orderedList","attrs":{"order":"x"},"content":[{"type":"listItem"}]}""")]
    [InlineData("""{"type":"date","attrs":{"timestamp":"-5"}}""")]
    [InlineData("""{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell"}]}]}""")]
    [InlineData("""42""")]
    [InlineData("""{"content":[]}""")]
    public void UnexpectedShapes_NeverThrow(string content)
    {
        var act = () => Text(content);
        act.Should().NotThrow();
    }

    [Fact]
    public void NotADocument_IsEmpty()
    {
        using var document = JsonDocument.Parse("""["doc"]""");
        AtlassianDocument.ToText(document.RootElement, 100).Should().BeEmpty();
    }
}
