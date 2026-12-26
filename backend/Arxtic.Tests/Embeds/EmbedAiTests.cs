using System.Text.Json;
using Arxtic.Domain.Documents;
using Arxtic.Tests.Tools;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Embeds;

/// <summary>
/// What the AI sees of an embed (CONTRACTS C42.5 "AI"): <c>read_document</c> (for agents and the assistant) shows each as
/// <c>[Embedded live section &lt;sectionId&gt;]</c>, never the other document's content, and a document-scope edit
/// treats it as a node: inserting next to it is fine, replacing or deleting it is <c>SectionNode</c>. A section run
/// never sees one: embeds sit outside sections. (No patch can add one either: the collab service refuses the marker,
/// <c>invalid-markdown</c>, as doc-core's and collab's tests pin.)
/// </summary>
public sealed class EmbedAiTests : IAsyncLifetime
{
    private ToolsHarness _t = null!;
    private static readonly Guid Embedded = Guid.Parse("2c0d6a9e-4b1f-4e2a-9c3d-5e6f7a8b9c0d");

    public Task InitializeAsync()
    {
        _t = new ToolsHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _t.DisposeAsync();

    [Fact]
    public async Task ReadDocument_ShowsAnEmbedAsItsPlaceholder_AndNothingElseOfIt()
    {
        var document = await _t.DocumentAsync($"# Pricing\nIntro words here\n<!-- arxtic:embed {Embedded} -->\nAfter the embed");
        var embed = _t.Collab.BlockIds(document)[2];

        var result = await _t.CallAsync(_t.Viewer, "read_document", new { documentId = document });

        var block = result.Structured.GetProperty("blocks").EnumerateArray().Single(b => b.GetProperty("id").GetString() == embed);
        block.GetProperty("type").GetString().Should().Be(ProjectionBlock.EmbedType);
        block.GetProperty("markdown").GetString().Should().Be($"[Embedded live section {Embedded}]");
        block.GetProperty("sectionId").ValueKind.Should().Be(JsonValueKind.Null, "it isn't inside a live section");
        result.Text.Should().Contain($"[Embedded live section {Embedded}]").And.NotContain("arxtic:embed");
        _t.Collab.Calls.Should().NotContain(c => c.Contains("render"), "a tool caller reads another document only through its own access");
    }

    [Fact]
    public async Task ADocumentScopeEdit_MayInsertNextToAnEmbed_ButNeverReplaceOrDeleteIt()
    {
        var document = await _t.DocumentAsync($"# Pricing\nIntro words here\n<!-- arxtic:embed {Embedded} -->");
        var blocks = _t.Collab.BlockIds(document);
        var embed = blocks[2];

        var result = await _t.CallAsync(_t.Member, "propose_edits", new
        {
            documentId = document,
            summary = "Around the embed",
            edits = new object[]
            {
                new { op = "insert_after", block = embed, markdown = "After the embed" },
                new { op = "replace", block = embed, markdown = "Its content, copied", baseHash = "x" },
                new { op = "delete", block = embed, baseHash = "x" }
            }
        });

        var json = result.Structured;
        json.GetProperty("applied").EnumerateArray().Select(a => a.GetInt32()).Should().Equal(0);
        json.GetProperty("dropped").EnumerateArray().Select(d => (d.GetProperty("edit").GetInt32(), d.GetProperty("reason").GetString()))
            .Should().Equal((1, "SectionNode"), (2, "SectionNode"));
        var (_, request) = _t.Collab.Patches.Last();
        request.Edits.Should().ContainSingle().Which.Op.Should().Be("insert_after");
    }
}
