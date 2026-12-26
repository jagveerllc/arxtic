using Arxtic.Application.Ai.Sections;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Ai.Sections;

/// <summary>The placeholder and leading-heading rules of CONTRACTS C8.</summary>
public sealed class SectionLayoutTests
{
    [Theory]
    [InlineData("paragraph", "_Arxtic fills this in._", true)]
    [InlineData("paragraph", "*Arxtic fills this in.*", true)]
    [InlineData("paragraph", "  _Arxtic fills this in._  ", true)]
    [InlineData("paragraph", "", true)]
    [InlineData("paragraph", "Arxtic fills this in.", false)] // typed by someone
    [InlineData("heading", "## Arxtic fills this in", false)]
    [InlineData("paragraph", "**ARXTIC FILLS THIS IN**", false)]
    [InlineData("paragraph", "_arxtic fills this in._", false)]
    [InlineData("paragraph", "_Arxtic fills this in._ And more.", false)]
    public void ThePlaceholder_IsAnExactParagraph(string type, string markdown, bool placeholder) =>
        SectionLayout.IsPlaceholder(new SectionBlock("b", type, markdown, markdown, "h")).Should().Be(placeholder);

    private static SectionBlock Heading(string id, string markdown) => new(id, "heading", markdown, markdown.TrimStart('#', ' '), id);
    private static SectionBlock Paragraph(string id, string markdown) => new(id, "paragraph", markdown, markdown.Trim('_', '*'), id);
    private static SectionBlock List(string id, string markdown) => new(id, "bulletList", markdown, markdown.TrimStart('-', ' '), id);

    [Fact]
    public void TheTitleHeading_IsAFirstHeadingWhoseTextIsTheSectionsTitle_EntriesGoBelowIt()
    {
        // A template section: its heading is its title.
        var heading = Heading("h", "## What they shipped");
        var placeholder = Paragraph("p", "_Arxtic fills this in._");
        var entry = List("e", "- One");
        const string title = "What they shipped";

        SectionLayout.LeadingHeading([heading, entry], "  what THEY   shipped ").Should().Be(heading, "trimmed, whitespace collapsed, any case");
        SectionLayout.OnlyPlaceholder([heading, placeholder], title).Should().BeTrue();
        SectionLayout.InsertPoint([heading, placeholder], title, top: true).Should().Be(("insert_after", heading));
        SectionLayout.InsertPoint([heading, entry], title, top: true).Should().Be(("insert_before", entry));
        SectionLayout.InsertPoint([heading, entry], title, top: false).Should().Be(("insert_after", entry));
        SectionLayout.InsertPoint([entry], title, top: true).Should().Be(("insert_before", entry));

        // Only its heading, matching: entries go after it.
        var pricing = Heading("t", "## Pricing");
        SectionLayout.InsertPoint([pricing], "pricing", top: true).Should().Be(("insert_after", pricing));
    }

    [Fact]
    public void AnotherFirstHeading_IsContent_SoTheTopIsAboveIt()
    {
        // Entries that are headings, under a section titled otherwise.
        var version = Heading("v", "### v1.0");
        var description = Paragraph("d", "Offline mode arrives.");
        SectionLayout.LeadingHeading([version, description], "Releases").Should().BeNull();
        SectionLayout.InsertPoint([version, description], "Releases", top: true).Should().Be(("insert_before", version));

        // Two headings at the start, neither the title.
        var shipped = Heading("s", "## Shipped");
        var week = Heading("w", "### This week");
        var item = List("a", "- a");
        SectionLayout.InsertPoint([shipped, week, item], "Updates", top: true).Should().Be(("insert_before", shipped), "nothing goes between them");
    }

    [Theory]
    [InlineData("v", true)] // the true top: before the heading entry
    [InlineData("d", false)] // between a heading entry and its description
    public void TheValidator_AllowsTheTrueTop_WhenTheFirstHeadingIsntTheTitle(string block, bool allowed)
    {
        var validator = new PatchValidator(Options.Create(new PatchValidatorOptions()));
        var context = SectionTestData.Context(SectionMode.AddItems, [Heading("v", "### v1.0"), Paragraph("d", "Offline mode arrives.")]) with
        {
            SectionTitle = "Releases"
        };
        var edit = validator.Validate(new BlockPatch(true, "Added.", [new PatchEdit(PatchOp.InsertBefore, block, "### v2.0",
            [new PatchCitation("s1", "Acme has two self-serve plans")])]), context).Edits.Single();

        if (allowed)
            edit.Verdict.Should().NotBe(EditVerdict.Dropped);
        else
            edit.Reasons.Should().Contain(EditReason.OpNotAllowed);
    }

    [Fact]
    public void TheValidator_LetsAddNewItemsReplaceOnlyAFirstFillsPlaceholder()
    {
        var validator = new PatchValidator(Options.Create(new PatchValidatorOptions()));
        var citation = new PatchCitation("s1", "Acme has two self-serve plans");
        EditVerdict Replace(IReadOnlyList<SectionBlock> blocks, string block) =>
            validator.Validate(new BlockPatch(true, "Added.", [new PatchEdit(PatchOp.Replace, block, "- Acme has two self-serve plans", [citation])]),
                SectionTestData.Context(SectionMode.AddItems, blocks) with { SectionTitle = "Releases" }).Edits.Single().Verdict;

        Replace([Heading("t", "## Releases"), Paragraph("p", "_Arxtic fills this in._")], "p").Should().NotBe(EditVerdict.Dropped, "the first fill");
        Replace([Heading("t", "## Releases"), List("a", "- a"), Paragraph("e", ""), List("b", "- b")], "e")
            .Should().Be(EditVerdict.Dropped, "an empty paragraph mid-section can't be written into");
    }

    [Fact]
    public void ThePlaceholder_CountsOnNeitherSideOfTheLargeDeletionShare()
    {
        var validator = new PatchValidator(Options.Create(new PatchValidatorOptions()));
        // The heading isn't the section's title ("Pricing"), so it's content a run may delete.
        var blocks = new[]
        {
            new SectionBlock("h", "heading", "## Plans", "Plans", "1"),
            new SectionBlock("p", "paragraph", "_Arxtic fills this in._", "Arxtic fills this in.", "2")
        };
        var context = SectionTestData.Context(SectionMode.KeepCurrent, blocks);
        BlockPatch Patch(params PatchEdit[] edits) => new(true, "Filled in.", edits);
        var fill = new PatchEdit(PatchOp.Replace, "p", "Acme has two self-serve plans and an enterprise tier.",
            [new PatchCitation("s1", "Acme has two self-serve plans")]);

        validator.Validate(Patch(fill), context).LargeDeletion.Should().BeFalse("replacing the placeholder deletes nothing anyone wrote");
        validator.Validate(Patch(fill, new PatchEdit(PatchOp.Delete, "h", null, [])), context).LargeDeletion
            .Should().BeTrue("deleting the heading still counts");

        // A title heading over only the placeholder is a first fill's: deleting it is dropped, never counted.
        var titled = SectionTestData.Context(SectionMode.KeepCurrent, [new SectionBlock("h", "heading", "## Pricing", "Pricing", "1"), blocks[1]]);
        var result = validator.Validate(Patch(fill, new PatchEdit(PatchOp.Delete, "h", null, [])), titled);
        result.Edits[1].Verdict.Should().Be(EditVerdict.Dropped);
        result.LargeDeletion.Should().BeFalse();
    }
}
