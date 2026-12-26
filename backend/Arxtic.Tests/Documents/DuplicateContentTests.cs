using System.Text.Json;
using Arxtic.Application.Documents.Duplication;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>What a duplicate reads from the original's reader view, and how it rewrites it (CONTRACTS C12).</summary>
public class DuplicateContentTests
{
    private static readonly Guid Kept = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Orphan = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Elsewhere = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid File = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Person = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid KeptCopy = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid FileCopy = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private static readonly JsonElement Original = JsonDocument.Parse($$$"""
        {"type":"doc","content":[
          {"type":"heading","attrs":{"id":"h1","level":1},"content":[{"type":"text","text":"Pricing"}]},
          {"type":"liveSection","attrs":{"id":"n1","sectionId":"{{{Kept}}}"},"content":[
            {"type":"paragraph","attrs":{"id":"p1"},"content":[
              {"type":"mention","attrs":{"kind":"user","id":"{{{Person}}}","label":"Olivia"}},
              {"type":"mention","attrs":{"kind":"document","id":"{{{Elsewhere}}}","label":"Plan"}},
              {"type":"mention","attrs":{"kind":"value","id":"{{{Kept}}}","label":"$49"}}]},
            {"type":"image","attrs":{"id":"i1","fileId":"{{{File}}}"}}]},
          {"type":"liveSection","attrs":{"id":"n2","sectionId":"{{{Orphan}}}"},"content":[
            {"type":"paragraph","attrs":{"id":"p2"},"content":[{"type":"text","text":"Kept text"}]},
            {"type":"paragraph","attrs":{"id":"p3"}}]},
          {"type":"sectionEmbed","attrs":{"id":"e1","sectionId":"{{{Kept}}}"}},
          {"type":"sectionEmbed","attrs":{"id":"e2","sectionId":"{{{Elsewhere}}}"}},
          {"type":"bulletList","attrs":{"id":"l1"},"content":[{"type":"listItem","content":[
            {"type":"paragraph","content":[{"type":"mention","attrs":{"id":"{{{Person}}}","label":"Olivia"}},
              {"type":"image","attrs":{"fileId":"not-a-uuid"}}]}]}]}
        ]}
        """).RootElement;

    [Fact]
    public void Read_FindsTheTopLevelSections_TheImagesFiles_AndThePeopleMentioned_EachOnce()
    {
        var references = DuplicateContent.Read(Original);

        references.SectionIds.Should().Equal(Kept, Orphan);
        references.FileIds.Should().Equal(File);
        references.MentionedUserIds.Should().Equal(Person);
    }

    [Fact]
    public void Rewrite_GivesRecreatedSectionsAndCopiedFilesTheirCopies_AndUnwrapsTheRest()
    {
        var rewritten = DuplicateContent.Rewrite(Original, new Dictionary<Guid, Guid> { [Kept] = KeptCopy }, new Dictionary<Guid, Guid> { [File] = FileCopy });

        var top = rewritten.GetProperty("content").EnumerateArray().ToList();
        top.Select(b => b.GetProperty("attrs").GetProperty("id").GetString()).Should().Equal("h1", "n1", "p2", "p3", "e1", "e2", "l1");
        top[1].GetProperty("attrs").GetProperty("sectionId").GetString().Should().Be(KeptCopy.ToString());
        top[1].GetProperty("content")[1].GetProperty("attrs").GetProperty("fileId").GetString().Should().Be(FileCopy.ToString());
        top[1].GetProperty("content")[0].GetProperty("content")[2].GetProperty("attrs").GetProperty("id").GetString().Should()
            .Be(KeptCopy.ToString(), "the live value shows the copy");
        top[4].GetProperty("attrs").GetProperty("sectionId").GetString().Should().Be(KeptCopy.ToString(), "the embed shows the copy");
        top[5].GetProperty("attrs").GetProperty("sectionId").GetString().Should().Be(Elsewhere.ToString(), "another document's section stays");
        rewritten.GetRawText().Should().NotContain(Kept.ToString()).And.NotContain(Orphan.ToString()).And.Contain("not-a-uuid");
        Original.GetRawText().Should().Contain(Kept.ToString(), "the original's content isn't changed");
    }

    [Fact]
    public void ContentNestedDeeperThanSystemTextJsonsDefault_IsRewritten()
    {
        var json = "{\"type\":\"doc\",\"content\":[" + string.Concat(Enumerable.Repeat("{\"type\":\"blockquote\",\"content\":[", 60)) +
                   $"{{\"type\":\"image\",\"attrs\":{{\"fileId\":\"{File}\"}}}}" + string.Concat(Enumerable.Repeat("]}", 60)) + "]}";
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 512 });

        DuplicateContent.Read(document.RootElement).FileIds.Should().Equal(File);
        var rewritten = DuplicateContent.Rewrite(document.RootElement, new Dictionary<Guid, Guid>(), new Dictionary<Guid, Guid> { [File] = FileCopy });

        rewritten.GetRawText().Should().Contain(FileCopy.ToString()).And.NotContain(File.ToString());
    }
}
