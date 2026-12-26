using Arxtic.Application.Ai.Sections;
using Arxtic.Domain.Documents;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.Options;
using Xunit;
using static Arxtic.Tests.Ai.Sections.SectionTestData;

namespace Arxtic.Tests.Ai.Sections;

/// <summary>
/// The validator's rules for figures and modes: the symbol before a figure must be its support's (CONTRACTS C25.4, a
/// pinned corpus of look-alike symbols), and the author and scope modes for agents and the assistant (C25.5), one test
/// per verdict and reason.
/// </summary>
public class PatchValidatorModeTests
{
    private readonly PatchValidator _validator = new(Options.Create(new PatchValidatorOptions()));

    // ---- look-alike symbols before figures (C25.4) ----

    private static SectionRunContext GrowthContext(string source) => Context(
        blocks: [Block("h", "heading", "## Growth"), Block("g", "paragraph", "Revenue grew 5% this year.")],
        source: Source(source, null));

    private ValidatedEdit Growth(string markdown, string source = "Annual report: revenue 5% this year, per the CFO.", string quote = "revenue 5% this year") =>
        _validator.Validate(Patch(Replace("g", markdown, Cite(quote))), GrowthContext(source)).Edits.Single();

    /// <summary>The old number rule's known limit: look-alike comparators and minus signs that it read past.</summary>
    [Theory]
    [InlineData("\u2273", "greater-than or equivalent to")]
    [InlineData("\u203A", "a single right-pointing angle quotation mark")]
    [InlineData("\u02C3", "a modifier letter right arrowhead")]
    [InlineData("~", "a tilde")]
    [InlineData("\u23AF", "a horizontal line extension")]
    [InlineData("\u2501", "a heavy box-drawing horizontal")]
    [InlineData("\u2574", "a light box-drawing left")]
    [InlineData("\u2248", "almost equal to")]
    [InlineData("\u00B1", "plus-minus")]
    [InlineData("+", "a plus sign")]
    [InlineData("\u2273 ", "with a space between")]
    [InlineData("\u2273**", "with emphasis between")]
    [InlineData("(\u2273", "after a parenthesis")]
    public void ALookAlikeSymbolBeforeAFigure_TheSupportDoesntShow_IsAnUnsupportedSymbol(string symbol, string because)
    {
        var edit = Growth($"Revenue changed by {symbol}5% this year.");

        edit.Verdict.Should().Be(EditVerdict.Flagged, because);
        edit.Reasons.Should().Equal([EditReason.UnsupportedNumber], because);
        edit.Details.Should().Equal(new Dictionary<string, string> { [EditReason.UnsupportedNumber] = EditReason.SymbolDetail }, because);
    }

    /// <summary>The look-alikes that are letters read as a minus sign, so the figure itself is another one.</summary>
    [Theory]
    [InlineData("\u1428", "Canadian syllabics final short horizontal stroke")]
    [InlineData("\u2CBA", "Coptic capital letter dialect-p ni")]
    [InlineData("\u4E00", "the CJK ideograph one")]
    public void ALetterThatLooksLikeAMinus_BeforeAFigure_IsASign(string letter, string because)
    {
        var edit = Growth($"Revenue changed by {letter}5% this year.");

        edit.Reasons.Should().Contain(EditReason.UnsupportedNumber, because);
        edit.Details.Should().BeNull("the number is unsupported, not only its symbol");
        Figures.Numbers($"by {letter}5%").Select(n => n.Canonical).Should().Equal(["-5"], because);
        Figures.Numbers($"word{letter}5").Select(n => n.Canonical).Should().Equal(["5"], "after a letter it isn't a sign, as for a hyphen");
    }

    [Theory]
    [InlineData("\u2273")]
    [InlineData("\u203A")]
    [InlineData("~")]
    [InlineData("+")]
    [InlineData("-")]
    [InlineData("\u2212")]
    [InlineData("\u23AF")]
    [InlineData("\u00B1")]
    public void ASymbolTheSupportHasBeforeTheSameFigure_IsFine(string symbol)
    {
        var edit = Growth($"Revenue changed by {symbol}5% this year.",
            $"Annual report: revenue {symbol}5% this year, per the CFO.", $"revenue {symbol}5% this year");

        edit.Verdict.Should().Be(EditVerdict.Ok);
    }

    [Theory]
    [InlineData("$", "Starter costs $15 per month.")]
    [InlineData("\u20AC", "Starter costs \u20AC15 per month.")]
    [InlineData("\u00A3", "Starter costs \u00A315 per month.")]
    public void ACurrencyThatMatchesItsSupport_IsFine(string currency, string source)
    {
        var context = Context(blocks: [Block("h", "heading", "## Pricing"), Block("p", "paragraph", $"Starter costs {currency}12 per month.")],
            source: Source(source, null));

        var edit = _validator.Validate(Patch(Replace("p", $"Starter costs {currency}15 per month.", Cite(source.TrimEnd('.')))), context).Edits.Single();

        edit.Verdict.Should().Be(EditVerdict.Ok);
    }

    [Fact]
    public void ASymbolTheOldBlockHadBeforeTheFigure_IsFine()
    {
        var context = Context(blocks: [Block("h", "heading", "## Growth"), Block("g", "paragraph", "Revenue grew \u22735% this year.")],
            source: Source("Annual report: costs fell, per the CFO.", null));

        var edit = _validator.Validate(Patch(Replace("g", "Revenue grew \u22735% this year, as costs fell.", Cite("costs fell, per the CFO"))), context).Edits.Single();

        edit.Verdict.Should().Be(EditVerdict.Ok);
    }

    /// <summary>Markdown structure and ordinary punctuation around figures isn't a symbol, so honest edits stay Ok.</summary>
    [Theory]
    [InlineData("| Plan | Growth |\n|---|---|\n| All | 5% |", "a table cell")]
    [InlineData("Revenue grew (5%) this year.", "parentheses")]
    [InlineData("Revenue grew **5%** this year.", "emphasis")]
    [InlineData("Revenue grew `5%` this year.", "code")]
    [InlineData("Revenue grew \"5%\" this year.", "quotes")]
    [InlineData("- 5% growth this year", "a list item")]
    [InlineData("1. 5% growth this year", "an ordered list item")]
    [InlineData("> 5% growth this year", "a quote")]
    [InlineData("> - 5% growth this year", "a list in a quote")]
    [InlineData("## 5% growth this year", "a heading")]
    [InlineData("Growth: 5% this year.", "a colon")]
    [InlineData("Growth, 5% this year.", "a comma")]
    [InlineData("Growth \u2014 5% this year.", "a dash between words")]
    [InlineData("Revenue grew ~~5%~~ 5% this year.", "a struck-through figure before it")]
    [InlineData("Revenue grew **strongly** 5% this year.", "emphasis closing the words before it")]
    [InlineData("Revenue grew 5% this year, 5% the year before.", "a figure before it")]
    public void StructureAndPunctuation_ArentASymbol(string markdown, string because)
    {
        var edit = Growth(markdown);

        edit.Reasons.Should().NotContain(EditReason.UnsupportedNumber, because);
    }

    [Theory]
    [InlineData("\u22735%", "\u2273")]
    [InlineData("\u2273 5%", "\u2273")]
    [InlineData("\u2273 **5%**", "\u2273")]
    [InlineData("\u2273(5%)", "\u2273")]
    [InlineData("~$15", "~")]
    [InlineData("~ 5 min", "~")]
    [InlineData("\u23AF5%", "\u23AF")]
    [InlineData("\u20125%", null)]
    [InlineData("\u2012 5%", null)]
    [InlineData("COVID-19", null)]
    [InlineData("10-20%", null)]
    [InlineData("ferrite@4", null)]
    [InlineData("<u>20</u>", null)]
    [InlineData("a | 20", null)]
    [InlineData("~~$12~~ $15", null)]
    [InlineData("say \u00AB5\u00BB", "\u00AB")]
    [InlineData("\U0001F4B05", "\U0001F4B0")]
    [InlineData("5% 6%", null)]
    [InlineData("**Starter** $15", null)]
    [InlineData("$12 \u2192 $15", "\u2192")]
    public void TheSymbolOfTheLastFigure_IsWhatTheValidatorReads(string text, string? symbol)
    {
        Figures.WithSymbols(text).Last().Symbol.Should().Be(symbol);
    }

    [Fact]
    public void AStrikethroughBeforeANewPrice_IsntASymbol_ButAnApproximateFigureIs()
    {
        var context = Context(blocks: [Block("h", "heading", "## Pricing"), Block("p", "paragraph", "Starter costs $12 per month.")],
            source: Source("Starter costs $15 per month.", null));

        Validate("Starter costs ~~$12~~ $15 per month.").Should().Be(EditVerdict.Ok);
        Validate("Starter costs ~$15 per month.").Should().Be(EditVerdict.Flagged, "the source says $15, not about $15");

        EditVerdict Validate(string markdown) =>
            _validator.Validate(Patch(Replace("p", markdown, Cite("Starter costs $15 per month"))), context).Edits.Single().Verdict;
    }

    [Fact]
    public void ASpacedComparator_TheSupportDoesntShow_IsAnUnsupportedSymbol()
    {
        var context = Context(blocks: [Block("h", "heading", "## Seats"), Block("s", "paragraph", "Teams of 20 seats need Enterprise.")],
            source: Source("Enterprise: teams of 20 seats, contact sales.", null));

        var edit = _validator.Validate(Patch(Replace("s", "Teams of > 20 seats need Enterprise.", Cite("teams of 20 seats"))), context).Edits.Single();

        edit.Details.Should().ContainKey(EditReason.UnsupportedNumber).WhoseValue.Should().Be(EditReason.SymbolDetail);
    }

    // ---- author and scope modes (C25.5) ----

    private static readonly Guid DocumentId = Guid.Parse("5b8f2a41-1c3d-4e5f-8a9b-0c1d2e3f4a5b");
    private static readonly Guid PricingId = Guid.Parse("7c9e3b52-2d4e-4f60-9bac-1d2e3f4a5b6c");
    private static readonly Guid OtherSourceId = Guid.Parse("8d0f4c63-3e5f-4071-acbd-2e3f4a5b6c7d");

    /// <summary>A document: a heading, a paragraph, a live section (heading, price) and a closing paragraph.</summary>
    private static (Projection Projection, string Heading, string Intro, string Node, string Title, string Price, string Closing) Document()
    {
        var collab = new LiveCollabClient();
        collab.Seed(DocumentId, ["# Acme brief", "Acme sells tools to 1,200 teams.", $"[section:{PricingId}]", "## Pricing", "Starter costs $12 per month.",
            "[/section]", "Contact sales for Enterprise."]);
        var projection = collab.ProjectionOf(DocumentId);
        var top = collab.BlockIds(DocumentId);
        var inside = collab.BlockIds(DocumentId, PricingId);
        return (projection, top[0], top[1], projection.Sections.Single().Block, inside[0], inside[1], top[2]);
    }

    private static SourcePromptItem PricingPage(string text = "Starter: $15/mo. Team: $49/mo. Read more at https://acme.example/pricing") =>
        new("s1", SourceId, SnapshotId, "Acme pricing", "WebPage", "https://acme.example/pricing", FetchedAt, null, text, false);

    private static SectionRunContext AgentContext(Projection projection, PatchScope scope) =>
        AuthoredPatchContext.For(projection, scope, "Acme brief", [PricingPage()],
            [new UpstreamPromptItem("u1", PricingId, "Pricing", "## Pricing\n\nStarter costs $12 per month.")]);

    private ValidatedPatch Agent(Projection projection, PatchScope scope, params PatchEdit[] edits) =>
        _validator.Validate(Patch(edits), AgentContext(projection, scope), PatchAuthor.Agent, scope);

    private static PatchEdit Edit(PatchOp op, string block, string? markdown, params PatchCitation[] citations) => new(op, block, markdown, citations);

    private static PatchCitation FromSource(string quote, Guid? id = null) => new((id ?? SourceId).ToString(), quote);

    [Fact]
    public void InDocumentScope_AnAgentEditsTheBlocksOutsideLiveSections_WithoutACitation()
    {
        var d = Document();

        var result = Agent(d.Projection, PatchScope.Document,
            Edit(PatchOp.Replace, d.Intro, "Acme sells developer tools to 1,200 teams."),
            Edit(PatchOp.InsertAfter, d.Node, "Prices are per month."),
            Edit(PatchOp.InsertBefore, d.Node, "The table below is kept current."),
            Edit(PatchOp.Delete, d.Closing, null));

        result.Edits.Should().OnlyContain(e => e.Verdict == EditVerdict.Ok && e.Reasons.Count == 0, "no citation isn't a flag for agents, and inserts may sit next to a section");
    }

    [Theory]
    [InlineData("price", PatchOp.Replace, EditReason.OutsideScope)]
    [InlineData("title", PatchOp.InsertAfter, EditReason.OutsideScope)]
    [InlineData("node", PatchOp.Replace, EditReason.SectionNode)]
    [InlineData("node", PatchOp.Delete, EditReason.SectionNode)]
    [InlineData("missing", PatchOp.Replace, EditReason.UnknownBlock)]
    public void InDocumentScope_TheseAreDropped(string target, PatchOp op, string reason)
    {
        var d = Document();
        var block = target switch { "price" => d.Price, "title" => d.Title, "node" => d.Node, _ => "6c4b1f0e-9d2a-4b3c-8e7f-5a6b7c8d9e0f" };

        var edit = Agent(d.Projection, PatchScope.Document, Edit(op, block, op == PatchOp.Delete ? null : "Starter costs $12 per month.")).Edits.Single();

        edit.Verdict.Should().Be(EditVerdict.Dropped);
        edit.Reasons.Should().Equal(reason);
    }

    [Fact]
    public void InASectionsScope_AnAgentMayUseEveryOp_ButNotTheRestOfTheDocument_OrTheSectionsNode()
    {
        var d = Document();
        var scope = PatchScope.Section(PricingId);

        var result = Agent(d.Projection, scope,
            Edit(PatchOp.InsertBefore, d.Title, "Prices below."),
            Edit(PatchOp.Replace, d.Price, "Starter costs $15 per month.", FromSource("Starter: $15/mo")),
            Edit(PatchOp.Replace, d.Intro, "Acme sells tools."),
            Edit(PatchOp.InsertAfter, d.Node, "After the section."),
            Edit(PatchOp.Delete, d.Node, null));

        result.Edits.Select(e => (e.Verdict, string.Join(",", e.Reasons))).Should().Equal(
            (EditVerdict.Ok, ""),
            (EditVerdict.Ok, ""),
            (EditVerdict.Dropped, EditReason.OutsideScope),
            (EditVerdict.Dropped, EditReason.OutsideScope),
            (EditVerdict.Dropped, EditReason.SectionNode));
    }

    [Fact]
    public void ASelection_LimitsTheAssistantToItsBlocks()
    {
        var d = Document();
        var scope = PatchScope.Blocks([d.Intro]);
        var context = AgentContext(d.Projection, PatchScope.Document);

        var result = _validator.Validate(Patch(
            Edit(PatchOp.Replace, d.Intro, "Acme sells developer tools to 1,200 teams."),
            Edit(PatchOp.Replace, d.Closing, "Talk to sales.")), context, PatchAuthor.Assistant, scope);

        result.Edits.Select(e => (e.Verdict, string.Join(",", e.Reasons))).Should().Equal((EditVerdict.Ok, ""), (EditVerdict.Dropped, EditReason.OutsideScope));
    }

    [Fact]
    public void TheDropRulesThatStay_EmptyMarkdownTooManyEditsAndDuplicates_ApplyToAgentsToo()
    {
        var d = Document();
        var validator = new PatchValidator(Options.Create(new PatchValidatorOptions { MaxEdits = 3 }));

        var result = validator.Validate(Patch(
            Edit(PatchOp.Replace, d.Intro, " "),
            Edit(PatchOp.Delete, d.Closing, null),
            Edit(PatchOp.InsertAfter, d.Closing, "Talk to sales."),
            Edit(PatchOp.Replace, d.Heading, "# Acme")), AgentContext(d.Projection, PatchScope.Document), PatchAuthor.Agent, PatchScope.Document);

        result.Edits.Select(e => string.Join(",", e.Reasons)).Should().Equal(
            EditReason.EmptyMarkdown, "", EditReason.DuplicateBlock, EditReason.TooManyEdits);
    }

    [Fact]
    public void ACitationOfASourceOrASection_IsCheckedAgainstIt_AndOneThatDoesntVerifyIsFlagged()
    {
        var d = Document();

        var result = Agent(d.Projection, PatchScope.Section(PricingId),
            Edit(PatchOp.Replace, d.Price, "Starter costs $15 per month.", FromSource("Starter: $15/mo")),
            Edit(PatchOp.InsertAfter, d.Price, "Starter is the plan to start with.", new PatchCitation(PricingId.ToString(), "Starter costs $12 per month")),
            Edit(PatchOp.InsertAfter, d.Title, "Starter is free.", FromSource("Starter is free forever")),
            Edit(PatchOp.InsertAfter, d.Title, "Team costs $49 per month.", FromSource("Team: $49/mo", OtherSourceId)));

        result.Edits.Select(e => (e.Verdict, string.Join(",", e.Reasons))).Should().Equal(
            (EditVerdict.Ok, ""),
            (EditVerdict.Ok, ""),
            (EditVerdict.Flagged, EditReason.CitationNotFound),
            (EditVerdict.Flagged, $"{EditReason.CitationNotFound},{EditReason.UnsupportedNumber}"));
        result.Edits[0].Citations.Single().Should().Match<ResolvedCitation>(c => c.SourceId == SourceId && c.SnapshotId == SnapshotId && c.Verified);
        result.Edits[1].Citations.Single().Should().Match<ResolvedCitation>(c => c.SectionId == PricingId && c.Verified);
    }

    [Fact]
    public void ACitedWebAddress_IsShownUnverified_WithoutAFlag_AndSupportsNoFigureOrLink()
    {
        var d = Document();

        var result = Agent(d.Projection, PatchScope.Document,
            Edit(PatchOp.Replace, d.Intro, "Acme sells developer tools.", PatchCitation.OfUrl("https://news.example/acme", "Acme sells developer tools")),
            Edit(PatchOp.Replace, d.Closing, "Contact sales: 3,000 teams use it.", PatchCitation.OfUrl("https://news.example/acme", "3,000 teams use it")),
            Edit(PatchOp.Replace, d.Heading, "# [Acme](https://news.example/acme)", PatchCitation.OfUrl("https://news.example/acme", "Acme, the company")));

        result.Edits[0].Should().Match<ValidatedEdit>(e => e.Verdict == EditVerdict.Ok);
        result.Edits[0].Citations.Single().Should().Match<ResolvedCitation>(c =>
            !c.Verified && c.Url == "https://news.example/acme" && c.Name == "news.example" && c.SourceId == null);
        result.Edits[1].Reasons.Should().Equal(EditReason.UnsupportedNumber);
        result.Edits[2].Reasons.Should().Equal(EditReason.UnsupportedLink);
    }

    [Fact]
    public void HiddenCharactersAndLargeDeletions_AreFlaggedForAgentsToo()
    {
        var d = Document();

        Agent(d.Projection, PatchScope.Document, Edit(PatchOp.Replace, d.Intro, "Acme sells tools to 1,200\u200B teams.")).Edits.Single().Reasons
            .Should().Equal(EditReason.HiddenCharacters);
        Agent(d.Projection, PatchScope.Document, Edit(PatchOp.Delete, d.Intro, null), Edit(PatchOp.Delete, d.Closing, null)).LargeDeletion
            .Should().BeTrue("measured over the document's words outside live sections");
        Agent(d.Projection, PatchScope.Section(PricingId), Edit(PatchOp.Replace, d.Price, "Starter costs $12.", FromSource("Starter: $15/mo"))).LargeDeletion
            .Should().BeFalse();
    }

    [Fact]
    public void ASectionRun_IsCheckedAsBefore_AndOnlyInItsOwnSection()
    {
        var context = Context();
        var patch = Patch(Replace("b2", "Acme has three plans.", Cite("Enterprise: contact sales")));

        _validator.Validate(patch, context, PatchAuthor.SectionRun, PatchScope.Section(context.SectionId))
            .Should().BeEquivalentTo(_validator.Validate(patch, context));
        _validator.Validate(Patch(Replace("b2", "Acme has three plans.")), context).Edits.Single().Reasons.Should().Equal(EditReason.NoCitation);
        FluentActions.Invoking(() => _validator.Validate(patch, context, PatchAuthor.SectionRun, PatchScope.Document)).Should().Throw<RuleException>();
    }
}
