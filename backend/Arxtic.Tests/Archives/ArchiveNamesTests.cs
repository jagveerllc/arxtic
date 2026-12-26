using System.Text.Json.Nodes;
using Arxtic.Application.Archives;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Archives;

/// <summary>Paths, titles and the content rewrite of archives (C48.1, C48.2).</summary>
public sealed class ArchiveNamesTests
{
    [Theory]
    [InlineData("Roadmap", "Roadmap")]
    [InlineData("Q3/Q4 plan", "Q3-Q4 plan")]
    [InlineData("a\\b", "a-b")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("  ...  ", "fallback")]
    [InlineData("", "fallback")]
    public void Segment_IsSafeOnEverySystem(string name, string expected) =>
        ArchivePaths.Segment(name, "fallback").Should().Be(expected);

    [Fact]
    public void Unique_NumbersNamesThatDifferOnlyInCase()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ArchivePaths.Unique("Plan", ".md", taken).Should().Be("Plan.md");
        ArchivePaths.Unique("plan", ".md", taken).Should().Be("plan 2.md");
        ArchivePaths.Unique("Plan", ".md", taken).Should().Be("Plan 3.md");
    }

    [Theory]
    [InlineData("Roadmap/Plan.md", "Roadmap/Plan/chart.png", "Plan/chart.png")]
    [InlineData("Roadmap/Plan.md", "Pricing/Starter plan.md", "../Pricing/Starter%20plan.md")]
    [InlineData("Roadmap/Plan.md", "Roadmap/Other.md", "Other.md")]
    public void Relative_WritesEncodedPathsBetweenFiles(string from, string to, string expected) =>
        ArchivePaths.Relative(from, to).Should().Be(expected);

    [Theory]
    [InlineData("Roadmap/Plan.md", "../Pricing/Starter%20plan.md#tiers", "Pricing/Starter plan.md")]
    [InlineData("Roadmap/Plan.md", "./img/a.png?raw=1", "Roadmap/img/a.png")]
    [InlineData("Plan.md", "../outside.md", null)]
    [InlineData("Plan.md", "#heading", null)]
    [InlineData("Plan.md", "a%00b.md", null)]
    public void Resolve_FollowsRelativeReferencesInsideTheArchive(string from, string target, string? expected) =>
        ArchivePaths.Resolve(from, target).Should().Be(expected);

    [Theory]
    [InlineData("Notes/Roadmap 0123456789abcdef0123456789ABCDEF.md", "Roadmap")]
    [InlineData("Notes/Roadmap.md", "Roadmap")]
    [InlineData("0123456789abcdef0123456789abcdef.md", "0123456789abcdef0123456789abcdef")]
    public void TitleFromFileName_DropsNotionPageIds(string path, string expected) =>
        ArchivePaths.TitleFromFileName(path).Should().Be(expected);

    [Fact]
    public void Titles_ComeFromFrontMatter_ThenTheFirstHeading_ThenTheFileName()
    {
        ArchiveTitles.FromMarkdown("---\ntitle: \"Q3 \\\"plan\\\"\"\ntags: [a]\n---\n\n# Q3 \"plan\"\n\nBody", "x.md")
            .Should().Be(("Q3 \"plan\"", "\nBody"));
        ArchiveTitles.FromMarkdown("---\ntitle: 'It''s here'\n---\nBody", "x.md").Title.Should().Be("It's here");
        ArchiveTitles.FromMarkdown("\n# Roadmap #\n\nBody", "x.md").Should().Be(("Roadmap", "\nBody"));
        ArchiveTitles.FromMarkdown("## Not a title\n\nBody", "Notes/Pricing 0123456789abcdef0123456789abcdef.md").Title.Should().Be("Pricing");
        ArchiveTitles.FromMarkdown("---\nno end", "Plan.md").Title.Should().Be("Plan");
        ArchiveTitles.FromHtml("<html><head><title>A &amp; B</title></head><h1>Other</h1>", "x.html").Should().Be("A & B");
        ArchiveTitles.FromHtml("<h1 class=\"t\">The <em>plan</em></h1>", "x.html").Should().Be("The plan");
        ArchiveTitles.FromHtml(string.Concat(Enumerable.Repeat("<title", 20_000)), "Slow.html").Should().Be("Slow");
    }

    [Fact]
    public void Ids_AreTheSameForTheSameArchiveAndKey()
    {
        var archive = Guid.NewGuid();

        ArchiveIds.For(archive, "document:a.md").Should().Be(ArchiveIds.For(archive, "document:a.md"));
        ArchiveIds.For(archive, "document:a.md").Should().NotBe(ArchiveIds.For(archive, "document:b.md"));
        ArchiveIds.For(archive, "document:a.md").ToString("D")[14].Should().Be('8', "a version 8 UUID");
    }

    [Fact]
    public void Content_PointsReferencesAtWhatTheImportMade_AndDropsTheRest()
    {
        var file = Guid.NewGuid();
        var document = Guid.NewGuid();
        var oldSection = Guid.NewGuid();
        var newSection = Guid.NewGuid();
        var lostSection = Guid.NewGuid();
        var oldDocument = Guid.NewGuid();
        var newDocument = Guid.NewGuid();
        var member = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var doc = JsonNode.Parse($$$"""
            {"type":"doc","content":[
              {"type":"image","attrs":{"fileId":"arxtic-import:0","alt":"chart"}},
              {"type":"image","attrs":{"fileId":"arxtic-import:9","alt":"lost"}},
              {"type":"paragraph","content":[
                {"type":"text","text":"plan","marks":[{"type":"link","attrs":{"href":"arxtic-import:1"}}]},
                {"type":"text","text":"gone","marks":[{"type":"link","attrs":{"href":"arxtic-import:2"}},{"type":"bold"}]},
                {"type":"text","text":"web","marks":[{"type":"link","attrs":{"href":"https://example.com"}}]},
                {"type":"text","text":"file","marks":[{"type":"link","attrs":{"href":"arxtic-file:{{{Guid.NewGuid()}}}"}}]},
                {"type":"text","text":"old","marks":[{"type":"link","attrs":{"href":"arxtic-document:{{{oldDocument}}}"}}]},
                {"type":"mention","attrs":{"kind":"user","id":"{{{member}}}","label":"Ann"}},
                {"type":"mention","attrs":{"kind":"user","id":"{{{stranger}}}","label":"Bob"}},
                {"type":"mention","attrs":{"kind":"value","id":"{{{oldSection}}}","label":"$49"}}
              ]},
              {"type":"liveSection","attrs":{"sectionId":"{{{oldSection}}}"},"content":[{"type":"paragraph"}]},
              {"type":"liveSection","attrs":{"sectionId":"{{{lostSection}}}"},"content":[{"type":"paragraph","content":[{"type":"text","text":"kept"}]}]},
              {"type":"sectionEmbed","attrs":{"sectionId":"{{{Guid.NewGuid()}}}"}}
            ]}
            """)!;
        var content = new ArchiveContent
        {
            Targets = new Dictionary<string, ArchiveTarget>
            {
                ["arxtic-import:0"] = new ArchiveTarget.Image(file),
                ["arxtic-import:1"] = new ArchiveTarget.Document(document)
            },
            Sections = new Dictionary<Guid, Guid> { [oldSection] = newSection },
            Documents = new Dictionary<Guid, Guid> { [oldDocument] = newDocument },
            KeepDocument = _ => false,
            KeepUser = id => id == member
        };

        var result = content.Rewrite(doc)["content"]!.AsArray();

        result[0]!["attrs"]!["fileId"]!.GetValue<string>().Should().Be(file.ToString("D"));
        result[1]!.ToJsonString().Should().Be("""{"type":"paragraph","content":[{"type":"text","text":"lost"}]}""");
        var inline = result[2]!["content"]!.AsArray();
        inline[0]!["marks"]![0]!["attrs"]!["href"]!.GetValue<string>().Should().Be($"arxtic-document:{document:D}");
        inline[1]!["marks"]!.AsArray().Should().ContainSingle().Which!["type"]!.GetValue<string>().Should().Be("bold");
        inline[2]!["marks"]![0]!["attrs"]!["href"]!.GetValue<string>().Should().Be("https://example.com");
        inline[3]!.AsObject().ContainsKey("marks").Should().BeFalse();
        inline[4]!["marks"]![0]!["attrs"]!["href"]!.GetValue<string>().Should().Be($"arxtic-document:{newDocument:D}");
        inline[5]!["type"]!.GetValue<string>().Should().Be("mention");
        inline[6]!.ToJsonString().Should().Be("""{"type":"text","text":"@Bob"}""");
        inline[7]!.ToJsonString().Should().Be("""{"type":"text","text":"$49"}""", "a live value stays as text");
        result[3]!["attrs"]!["sectionId"]!.GetValue<string>().Should().Be(newSection.ToString("D"));
        result[4]!.ToJsonString().Should().Be("""{"type":"paragraph","content":[{"type":"text","text":"kept"}]}""");
        result.Should().HaveCount(5, "the embed goes");
        (content.DroppedImages, content.DroppedLinks, content.UnwrappedSections).Should().Be((1, 2, 1));
    }
}
