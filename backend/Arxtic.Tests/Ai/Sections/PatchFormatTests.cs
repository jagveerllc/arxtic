using System.Text.Json;
using Arxtic.Application.Ai.Sections;
using FluentAssertions;
using Jagveer.Platform.Runtime.Ai;
using Xunit;

namespace Arxtic.Tests.Ai.Sections;

/// <summary>Parsing the model's patch, the wire names of ops, C2 normalization and the structural schema check.</summary>
public class PatchFormatTests
{
    [Fact]
    public void FromJson_ReadsEveryField()
    {
        var json = JsonDocument.Parse("""
            {"changed":true,"summary":"Price rose.","edits":[
              {"op":"replace","block":"b2","markdown":"New","citations":[{"source":"s1","quote":"Starter $15/mo"}]},
              {"op":"insert_after","block":"b2","markdown":"More","citations":[]},
              {"op":"insert_before","block":"b1","markdown":"Top","citations":[{"source":"u1"}]},
              {"op":"delete","block":"b3","citations":[]}
            ]}
            """).RootElement;

        var patch = BlockPatch.FromJson(json);

        patch.Changed.Should().BeTrue();
        patch.Summary.Should().Be("Price rose.");
        patch.Edits.Select(e => e.Op).Should().Equal(PatchOp.Replace, PatchOp.InsertAfter, PatchOp.InsertBefore, PatchOp.Delete);
        patch.Edits[0].Citations.Should().Equal(new PatchCitation("s1", "Starter $15/mo"));
        patch.Edits[2].Citations.Should().BeEmpty("a citation without a quote is skipped");
        patch.Edits[3].Markdown.Should().BeNull();
    }

    [Theory]
    [InlineData("""[]""")]
    [InlineData("""{"changed":true,"summary":"","edits":[{"op":"move","block":"b1","citations":[]}]}""")]
    [InlineData("""{"changed":true,"summary":"","edits":["replace"]}""")]
    public void FromJson_RejectsOtherShapes(string json) =>
        FluentActions.Invoking(() => BlockPatch.FromJson(JsonDocument.Parse(json).RootElement)).Should().Throw<FormatException>();

    [Fact]
    public void PatchOp_SerializesWithItsWireName()
    {
        JsonSerializer.Serialize(new PatchEdit(PatchOp.InsertAfter, "b1", "x", []))
            .Should().Contain("\"Op\":\"insert_after\"");
        PatchOp.InsertBefore.ToWireName().Should().Be("insert_before");
        PatchOps.TryParse("delete", out var op).Should().BeTrue();
        op.Should().Be(PatchOp.Delete);
    }

    [Theory]
    [InlineData("  a \t\n b  ", "a b")]
    [InlineData("“quoted” ‘single’", "\"quoted\" 'single'")]
    [InlineData("2024–2026 — now", "2024-2026 - now")]
    [InlineData("no break", "no break")]
    [InlineData("Ａｂｃ ﬁ", "Abc fi")]
    [InlineData(null, "")]
    [InlineData("a\u0085b\uFEFFc", "a b c")]
    [InlineData("\uFEFF x\u2028\u2029y\u3000\u1680z \u0085", "x y z")]
    [InlineData("tab\tline\nfeed\vform\fcr\r end", "tab line feed form cr end")]
    [InlineData("zero\u200Bwidth", "zero\u200Bwidth")]
    public void Normalize_FollowsC2(string? input, string expected) =>
        TextNormalization.Normalize(input).Should().Be(expected);

    [Fact]
    public void WhitespaceClass_IsExactlyTheContractsClass()
    {
        var contract = "\t\n\v\f\r \u0085\u00A0\u1680\u2028\u2029\u202F\u205F\u3000\uFEFF" +
                       string.Concat(Enumerable.Range(0x2000, 11).Select(c => (char)c));
        var regex = new System.Text.RegularExpressions.Regex(TextNormalization.WhitespaceClass);

        Enumerable.Range(0, 0x10000).Select(c => (char)c).Where(c => regex.IsMatch(c.ToString()))
            .Should().BeEquivalentTo(contract.ToCharArray());
    }

    [Fact]
    public void NormalizeLoose_DropsMarkdownPunctuationAndCase() =>
        TextNormalization.NormalizeLoose("| **Starter** | `$15` |").Should().Be("starter $15");
}
