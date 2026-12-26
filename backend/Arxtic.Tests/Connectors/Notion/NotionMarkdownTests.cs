using System.Text.Json;
using Arxtic.Infrastructure.Connectors.Notion;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Connectors.Notion;

/// <summary>Notion's property values and rich text as text (CONTRACTS C37.3), beyond the fixtures' columns.</summary>
public class NotionMarkdownTests
{
    [Theory]
    [InlineData("""{"type":"multi_select","multi_select":[{"name":"web"},{"name":"api"}]}""", "web, api")]
    [InlineData("""{"type":"formula","formula":{"type":"string","string":"On track"}}""", "On track")]
    [InlineData("""{"type":"formula","formula":{"type":"number","number":4.5}}""", "4.5")]
    [InlineData("""{"type":"formula","formula":{"type":"boolean","boolean":false}}""", "No")]
    [InlineData("""{"type":"formula","formula":{"type":"date","date":{"start":"2026-12-01","end":"2026-12-05"}}}""", "2026-12-01 → 2026-12-05")]
    [InlineData("""{"type":"rollup","rollup":{"type":"number","number":12,"function":"sum"}}""", "12")]
    [InlineData("""{"type":"rollup","rollup":{"type":"array","array":[{"type":"title","title":[{"plain_text":"A"}]},{"type":"number","number":3}],"function":"show_original"}}""", "A, 3")]
    [InlineData("""{"type":"relation","relation":[{"id":"a"},{"id":"b"}],"has_more":false}""", "2 pages")]
    [InlineData("""{"type":"relation","relation":[{"id":"a"}],"has_more":false}""", "1 page")]
    [InlineData("""{"type":"relation","relation":[],"has_more":false}""", "")]
    [InlineData("""{"type":"unique_id","unique_id":{"prefix":"TASK","number":7}}""", "TASK-7")]
    [InlineData("""{"type":"unique_id","unique_id":{"prefix":null,"number":7}}""", "7")]
    [InlineData("""{"type":"files","files":[{"name":"plan.pdf","type":"file","file":{"url":"https://files.example.org/signed?sig=1"}}]}""", "plan.pdf")]
    [InlineData("""{"type":"people","people":[{"object":"user","id":"u1","name":"Ada"},{"object":"user","id":"u2","name":null,"person":{"email":"lin@example.org"}},{"object":"user","id":"u3","name":"bob@example.org"}]}""", "Ada")]
    [InlineData("""{"type":"created_by","created_by":{"object":"user","id":"u1","name":"Ada"}}""", "Ada")]
    [InlineData("""{"type":"checkbox","checkbox":true}""", "Yes")]
    [InlineData("""{"type":"phone_number","phone_number":"+44 20 7946 0000"}""", "+44 20 7946 0000")]
    [InlineData("""{"type":"last_edited_time","last_edited_time":"2026-12-01T10:00:00.000Z"}""", "2026-12-01T10:00:00.000Z")]
    [InlineData("""{"type":"verification","verification":{"state":"verified"}}""", "verified")]
    [InlineData("""{"type":"place","place":{"name":"HQ","address":"1 Main St"}}""", "HQ")]
    [InlineData("""{"type":"rich_text","rich_text":[{"plain_text":"a | b\nc"}]}""", "a \\| b c")]
    [InlineData("""{"type":"button","button":{}}""", "")]
    [InlineData("""{"type":"something_new","something_new":{"x":1}}""", "")]
    [InlineData("""{"type":"select","select":null}""", "")]
    public void APropertyValue_IsOneLineOfText(string property, string text)
    {
        using var json = JsonDocument.Parse(property);

        NotionMarkdown.PropertyValue(json.RootElement).Should().Be(text);
    }

    [Fact]
    public void ALongValue_IsCut()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { type = "rich_text", rich_text = new[] { new { plain_text = new string('x', 500) } } }));

        NotionMarkdown.PropertyValue(json.RootElement).Should().Be(new string('x', NotionMarkdown.MaxCellChars) + "…");
    }

    [Theory]
    [InlineData("""[{"type":"text","text":{"content":" bold ","link":null},"annotations":{"bold":true},"plain_text":" bold "}]""", " **bold** ")]
    [InlineData("""[{"type":"text","text":{"content":"a","link":null},"annotations":{"bold":true,"color":"red"},"plain_text":"a"},{"type":"text","text":{"content":"b","link":null},"annotations":{"bold":true,"color":"blue"},"plain_text":"b"}]""", "**ab**")]
    [InlineData("""[{"type":"text","text":{"content":"x","link":{"url":"javascript:alert(1)"}},"annotations":{},"plain_text":"x","href":"javascript:alert(1)"}]""", "x")]
    [InlineData("""[{"type":"text","text":{"content":"a [b]","link":{"url":"https://example.org/a (b)"}},"annotations":{},"plain_text":"a [b]"}]""", "[a \\[b\\]](<https://example.org/a (b)>)")]
    [InlineData("""[{"type":"text","text":{"content":"run `x`","link":null},"annotations":{"code":true},"plain_text":"run `x`"}]""", "`` run `x` ``")]
    public void RichText_KeepsItsMarksAndSafeLinks(string richText, string markdown)
    {
        using var json = JsonDocument.Parse(richText);

        NotionMarkdown.RichText(json.RootElement).Should().Be(markdown);
    }
}
