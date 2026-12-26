using Arxtic.Application.Ai.Sections;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;
using static Arxtic.Tests.Ai.Sections.SectionTestData;

namespace Arxtic.Tests.Ai.Sections;

public class PatchValidatorTests
{
    private const string NewTable = """
        | Plan | Price | Seats |
        |---|---|---|
        | Starter | $15 | 3 seats |
        | Team | $49 | 20 seats |
        """;

    private readonly PatchValidator _validator = new(Options.Create(new PatchValidatorOptions()));

    [Fact]
    public void SupportedEdit_IsOk_WithItsCitationResolved()
    {
        var result = _validator.Validate(Patch(Replace("b3", NewTable, Cite("Starter: $15/mo for up to 3 seats."))), Context());

        result.Changed.Should().BeTrue();
        result.LargeDeletion.Should().BeFalse();
        var edit = result.Edits.Should().ContainSingle().Subject;
        edit.Verdict.Should().Be(EditVerdict.Ok);
        edit.Reasons.Should().BeEmpty();
        edit.Citations.Should().ContainSingle().Which.Should().Be(new ResolvedCitation(
            "s1", "Acme pricing", "Starter: $15/mo for up to 3 seats.", SourceId, SnapshotId, null,
            "https://acme.example/pricing", FetchedAt, true));
    }

    [Fact]
    public void AnInputThatSaysSomethingElse_FlagsTheEdit_AndIsShownBesideWhatSupportsIt()
    {
        var edit = Replace("b2", "Acme has 1,200 teams on two plans.", Cite("Acme sells developer tools to 1,200 teams", "u1"));

        var result = Single(Patch(edit with { Disagrees = [Cite("Team: $49/mo for up to 20 seats.")] }));

        result.Verdict.Should().Be(EditVerdict.Flagged);
        result.Reasons.Should().Equal(EditReason.SourcesDisagree);
        result.Citations.Select(c => (c.Key, c.Verified, c.Disagrees)).Should().Equal(("u1", true, false), ("s1", true, true));
    }

    [Theory]
    [InlineData("s1", "Team: $49/mo for up to 20 seats.", "it is the input the edit follows")]
    [InlineData("u1", "Acme sells developer tools to 900 teams", "it doesn't say that")]
    [InlineData("s9", "Team: $49/mo for up to 20 seats.", "there is no such input")]
    public void ADisagreementNobodyCanCheck_IsLeftOut(string key, string quote, string because)
    {
        var edit = Replace("b3", NewTable, Cite("Starter: $15/mo for up to 3 seats."));

        var result = Single(Patch(edit with { Disagrees = [Cite(quote, key)] }));

        result.Verdict.Should().Be(EditVerdict.Ok, because);
        result.Citations.Should().ContainSingle();
    }

    [Fact]
    public void WhatADisagreeingInputSays_NeverSupportsTheEdit()
    {
        var edit = Replace("b2", "Acme has 1,200 teams and charges $49.", Cite("Acme sells developer tools to 1,200 teams", "u1"));

        var result = Single(Patch(edit with { Disagrees = [Cite("Team: $49/mo for up to 20 seats.")] }));

        result.Reasons.Should().Equal(EditReason.UnsupportedNumber, EditReason.SourcesDisagree);
    }

    [Fact]
    public void NoCitation_IsFlagged()
    {
        var edit = Single(Patch(Replace("b2", "Acme has two self-serve plans and an enterprise tier, sold by sales.")));

        edit.Verdict.Should().Be(EditVerdict.Flagged);
        edit.Reasons.Should().Equal(EditReason.NoCitation);
    }

    [Theory]
    [InlineData("s1", "Starter: $15/month", "not in the source")]
    [InlineData("s1", "Starter", "shorter than 8 characters")]
    [InlineData("s9", "Starter: $15/mo for up to 3 seats.", "an unknown key")]
    [InlineData("u1", "Starter: $15/mo for up to 3 seats.", "in another input")]
    public void QuoteThatDoesNotVerify_IsFlaggedCitationNotFound(string key, string quote, string because)
    {
        var edit = Single(Patch(Replace("b3", NewTable, Cite("Starter: $15/mo for up to 3 seats."), Cite(quote, key))));

        edit.Verdict.Should().Be(EditVerdict.Flagged, because);
        edit.Reasons.Should().Equal(EditReason.CitationNotFound);
        edit.Citations[0].Verified.Should().BeTrue();
        edit.Citations[1].Verified.Should().BeFalse();
    }

    [Theory]
    [InlineData("Starter: $15/mo   for up to 3 seats.", "a non-breaking space and a run of spaces")]
    [InlineData("STARTER: $15/MO for up to 3 seats", "case differs")]
    [InlineData("Acme sells developer tools to 1,200 teams", "upstream Markdown without its emphasis")]
    public void QuoteAfterNormalization_Verifies(string quote, string because)
    {
        var key = quote.StartsWith("Acme", StringComparison.Ordinal) ? "u1" : "s1";

        var edit = Single(Patch(Replace("b2", "Acme has two self-serve plans and an enterprise tier.", Cite(quote, key))));

        edit.Citations.Single().Verified.Should().BeTrue(because);
        edit.Verdict.Should().Be(EditVerdict.Ok);
    }

    [Theory]
    [InlineData("+Starter: $15/mo for up to 3 seats.", true, "an added line with its marker")]
    [InlineData("-Starter: $12/mo for up to 3 seats.\n+Starter: $15/mo for up to 3 seats.", true, "an old and a new line paired up")]
    [InlineData("-Starter: $12/mo for up to 3 seats.\n+Starter: $15/mo for up to 3 seats.\n Team: $49/mo for up to 20 seats.", true, "whole diff lines, in order and next to each other")]
    [InlineData("-Starter: $12/mo for up to 3 seats.\n Team: $49/mo for up to 20 seats.\n+Starter: $15/mo for up to 3 seats.", false, "out of the diff's order")]
    [InlineData("-Starter: $12/mo for up to 3 seats.\n Team: $49/mo for up to 20 seats.", true, "consecutive in the old view (only an added line between)")]
    [InlineData("+Starter: $15/mo for up to 3 seats.\n-Starter: $12/mo for up to 3 seats.", false, "a new line before its old one is out of order")]
    [InlineData("+Starter: $99/mo for up to 3 seats.", false, "not in the source")]
    [InlineData("Team: $49/mo for up to 20 seats.\nStarter: $15/mo for up to 3 seats.", false, "lines without markers must be one contiguous passage")]
    [InlineData("+Team: $49/mo for up to 20 seats.\n+Starter: $15/mo for up to 3 seats.", false, "a context line quoted as an added one")]
    [InlineData("+Starter: $15/mo\n Team: $49/mo for up to 20 seats.", false, "part of a diff line")]
    [InlineData("Starter: $\n49/mo for up to 20 seats.", false, "fragments of two lines")]
    [InlineData("Enterprise: contact\n$49/mo for up to 20 seats.", false, "fragments of two lines")]
    [InlineData("Team: $49/mo for up to 20 seats.\nTeam", false, "a short line")]
    public void MultiLineQuotes_VerifyOnlyAsWholeDiffLinesOrOnePassage(string quote, bool verified, string because)
    {
        var edit = Single(Patch(Replace("b2", "Acme has two self-serve plans and an enterprise tier.", Cite(quote))));

        edit.Citations.Single().Verified.Should().Be(verified, because);
    }

    [Theory]
    [InlineData(" ### Starter\n $49 per month", "Starter: $49 per month.", false, "two context lines with changes between them")]
    [InlineData(" ### Team\n+$15 per month", "Team: $15 per month.", false, "lines in the wrong order")]
    [InlineData(" ### Starter\n-$12 per month", "Starter was $12 per month.", true, "consecutive in the old view")]
    [InlineData(" ### Starter\n+$15 per month", "Starter: $15 per month.", true, "consecutive in the new view")]
    [InlineData("+$15 per month\n ### Team\n $49 per month", "Starter: $15; Team: $49 per month.", true, "three lines of the new view")]
    [InlineData("-$12 per month\n ### Team", "Team.", true, "the old view skips the added line")]
    [InlineData("-$12 per month\n+$15 per month\n ### Team\n $49 per month", "Starter: $15; Team: $49.", true, "a changed pair, then context")]
    public void MultiLineQuotes_MustBeInOrderAndNextToEachOther(string quote, string markdown, bool verified, string because)
    {
        const string page = "### Starter\n$15 per month\n### Team\n$49 per month";
        const string diff = "@@ -1,4 +1,4 @@\n ### Starter\n-$12 per month\n+$15 per month\n ### Team\n $49 per month";
        var context = Context(source: Source(page, diff));
        var op = markdown == "Starter was $12 per month." ? PatchOp.Delete : PatchOp.Replace;
        var edit = new PatchEdit(op, "b2", op == PatchOp.Delete ? null : markdown, [Cite(quote)]);

        var result = _validator.Validate(Patch(edit), context).Edits.Single();

        result.Citations.Single().Verified.Should().Be(verified, because);
    }

    [Theory]
    [InlineData("-L40S, 48 GB: $1.80/hr\n+L40S, 48 GB: $1.55/hr", true, "the first old/new pair of a change block")]
    [InlineData("-H100, 80 GB: $3.20/hr\n+H100, 80 GB: $2.85/hr", true, "the second pair, with a new line between")]
    [InlineData("-L40S, 48 GB: $1.80/hr\n-H100, 80 GB: $3.20/hr", false, "consecutive removed lines support only a delete")]
    [InlineData("-L40S, 48 GB: $1.80/hr\n+H100, 80 GB: $2.85/hr\n+H200, 141 GB: $4.10/hr", false, "a removed line followed by another row's new line")]
    [InlineData("-H100, 80 GB: $3.20/hr\n+H100, 80 GB: $2.85/hr\n+H200, 141 GB: $4.10/hr", true, "a pair, then the next added line")]
    [InlineData(" A10, 24 GB: $0.75/hr\n+L40S, 48 GB: $1.55/hr", true, "context, then the first new line")]
    [InlineData(" A10, 24 GB: $0.75/hr\n+H100, 80 GB: $2.85/hr", false, "a new line comes between in the new view")]
    [InlineData("+H200, 141 GB: $4.10/hr\n-H100, 80 GB: $3.20/hr", false, "out of order")]
    public void OldAndNewLines_PairUpWithinAChangeBlock(string quote, bool verified, string because)
    {
        const string page = "On-demand GPU instances\nA10, 24 GB: $0.75/hr\nL40S, 48 GB: $1.55/hr\nH100, 80 GB: $2.85/hr\nH200, 141 GB: $4.10/hr";
        const string diff = "@@ -1,4 +1,5 @@\n On-demand GPU instances\n A10, 24 GB: $0.75/hr\n-L40S, 48 GB: $1.80/hr\n-H100, 80 GB: $3.20/hr\n" +
                            "+L40S, 48 GB: $1.55/hr\n+H100, 80 GB: $2.85/hr\n+H200, 141 GB: $4.10/hr";
        var context = Context(source: Source(page, diff));

        var edit = _validator.Validate(Patch(Replace("b2", "GPU prices changed.", Cite(quote))), context).Edits.Single();

        edit.Citations.Single().Verified.Should().Be(verified, because);
    }

    [Theory]
    [InlineData("-### Team\n+$15 per month", false, "Team's old heading paired with Starter's new price")]
    [InlineData("-### Team\n+$49 per month", false, "the second removed line paired with the third added one")]
    [InlineData("-### Team\n-$40 per month\n+$49 per month", false, "a removed line not followed by its counterpart")]
    [InlineData("-$40 per month\n+$49 per month", true, "the third removed line and the third added one")]
    [InlineData("-### Team\n+### Business\n+$49 per month", true, "a pair, then the next added line")]
    [InlineData("-$12 per month\n+$15 per month", true, "the first pair")]
    [InlineData(" ### Starter\n-$12 per month\n+$15 per month", true, "context, then the first pair")]
    [InlineData("-$12 per month\n-### Team\n-$40 per month", false, "only removed lines: supports a delete only")]
    [InlineData("+$15 per month\n+### Business\n+$49 per month", true, "only added lines")]
    [InlineData("-$40 per month", false, "a removed line alone: supports a delete only")]
    public void OldAndNewLines_PairUpByPosition(string quote, bool verified, string because)
    {
        const string page = "### Starter\n$15 per month\n### Business\n$49 per month";
        const string diff = "@@ -1,4 +1,4 @@\n ### Starter\n-$12 per month\n-### Team\n-$40 per month\n" +
                            "+$15 per month\n+### Business\n+$49 per month";
        var context = Context(source: Source(page, diff));

        var edit = _validator.Validate(Patch(Replace("b2", "Team: $15 per month.", Cite(quote))), context).Edits.Single();

        edit.Citations.Single().Verified.Should().Be(verified, because);
    }

    [Theory]
    [InlineData("Cases of COVID-19 rose in 2026.", "19 rose in 2026.", true, "a hyphen after a letter isn't a minus")]
    [InlineData("Released 2026-10-28 worldwide.", "28 worldwide.", true, "a hyphen after a digit isn't a minus")]
    [InlineData("Revenue growth: -5% this year.", "5% this year.", false, "a minus after a space is a sign")]
    [InlineData("Revenue growth: -5% this year.", "Revenue growth: -", false, "a quote ending on a sign")]
    [InlineData("Cases of COVID-19 rose in 2026.", "Cases of COVID-", true, "a quote ending on a hyphen")]
    public void HyphensAndMinusSigns_AreToldApart(string source, string quote, bool verified, string because)
    {
        var context = Context(source: Source(source, diff: null));

        var edit = _validator.Validate(Patch(Replace("b2", "Acme grew.", Cite(quote))), context).Edits.Single();

        edit.Citations.Single().Verified.Should().Be(verified, because);
    }

    [Fact]
    public void LinesOfDifferentHunks_AreNotNextToEachOther()
    {
        const string diff = "@@ -1,2 +1,2 @@\n-Starter: $12/mo for up to 3 seats.\n+Starter: $15/mo for up to 3 seats.\n" +
                            "@@ -9,2 +9,2 @@\n-Team: $49/mo for up to 20 seats.\n+Team: $59/mo for up to 20 seats.";
        var context = Context(source: Source("Starter: $15/mo for up to 3 seats.\n...\nTeam: $59/mo for up to 20 seats.", diff));

        var edit = _validator.Validate(Patch(Replace("b2", "Starter $15, Team $59.",
            Cite("+Starter: $15/mo for up to 3 seats.\n-Team: $49/mo for up to 20 seats."))), context).Edits.Single();

        edit.Citations.Single().Verified.Should().BeFalse();
    }

    [Theory]
    [InlineData("Revenue growth: -5% this year.", "5% this year.", "a minus before a digit belongs to the number")]
    [InlineData("Revenue growth: \u22125% this year.", "5% this year.", "so does a minus sign")]
    [InlineData("Enterprise: 1 500 \u20ac per month.", "Enterprise: 1", "a digit group joined by a space")]
    [InlineData("Enterprise: 1\u00a0500 per month.", "Enterprise: 1", "a digit group joined by a non-breaking space")]
    [InlineData("Enterprise: 1\u202f500 per month.", "Enterprise: 1", "a digit group joined by U+202F")]
    [InlineData("Enterprise: 1'500 per month.", "Enterprise: 1", "a digit group joined by an apostrophe")]
    [InlineData("Enterprise: 1 500 per month.", "500 per month.", "the end of a digit group")]
    [InlineData("Revenue growth: -5% this year.", "Revenue growth: -", "ends right before a number's digits")]
    public void QuoteCuttingANumber_DoesNotVerify(string source, string quote, string because)
    {
        var context = Context(source: Source(source, diff: null));

        var edit = _validator.Validate(Patch(Replace("b2", "Acme grew.", Cite(quote))), context).Edits.Single();

        edit.Citations.Single().Verified.Should().BeFalse(because);
    }

    [Theory]
    [InlineData("Starter: 1 500 users.", "Starter: 1,500 users.", false, "a digit group is the same number as 1,500")]
    [InlineData("Starter costs 15 EUR/mo.", "Starter: $15/mo for up to 3 seats.", true, "an ISO code after the number is its currency")]
    [InlineData("Starter costs EUR 15.", "Starter: USD 15 per month.", true, "ISO codes before the number differ")]
    [InlineData("Starter costs $15.", "Starter: USD 15 per month.", false, "USD is $")]
    [InlineData("Starter costs 15\u20ac.", "Starter: \u20ac15 per month.", false, "a symbol after the number")]
    [InlineData("Starter costs 1'500 CHF.", "Starter: CHF 1 500 per month.", false, "a digit group with a code")]
    public void Numbers_ReadDigitGroupsAndCurrencyCodes(string markdown, string quote, bool unsupported, string because)
    {
        var context = Context(source: Source("Starter: 1,500 users.\nStarter: USD 15 per month.\nStarter: \u20ac15 per month.\n" +
                                             "Starter: CHF 1 500 per month.\n" + SourceText));

        var edit = _validator.Validate(Patch(Replace("b2", markdown, Cite(quote))), context).Edits.Single();

        edit.Citations.Single().Verified.Should().BeTrue();
        edit.Reasons.Contains(EditReason.UnsupportedNumber).Should().Be(unsupported, because);
    }

    [Theory]
    [InlineData("Starter costs $5/mo.", "5/mo for up to 3 seats.", "starts inside a run of digits")]
    [InlineData("Team costs $4 a month.", "Team: $4", "ends inside a run of digits")]
    [InlineData("Acme has a Team plan.", "eam: $49/mo for up to 20 seats.", "starts inside a word")]
    [InlineData("Acme offers Enterprise.", "Enterprise: contact sale", "ends inside a word")]
    public void QuoteMatchingInsideAWordOrNumber_IsCitationNotFound(string markdown, string quote, string because)
    {
        var edit = Single(Patch(Replace("b2", markdown, Cite(quote))));

        edit.Citations.Single().Verified.Should().BeFalse(because);
        edit.Reasons.Should().Contain(EditReason.CitationNotFound);
    }

    [Fact]
    public void QuoteEndingInsideADecimal_DoesNotVerify()
    {
        var context = Context(source: Source("Team: $49.50/mo for up to 20 seats."));

        var edit = _validator.Validate(Patch(Replace("b2", "Team costs $49.", Cite("Team: $49"))), context).Edits.Single();

        edit.Citations.Single().Verified.Should().BeFalse();
    }

    [Fact]
    public void StruckThroughText_CannotBeQuoted()
    {
        var context = Context(source: Source("Starter: ~~$12~~ $15/mo for up to 3 seats."));

        var stale = _validator.Validate(Patch(Replace("b2", "Starter costs $12.", Cite("Starter: $12"))), context).Edits.Single();
        var current = _validator.Validate(Patch(Replace("b2", "Starter costs $15.", Cite("Starter: $15/mo for up to 3 seats."))), context).Edits.Single();

        stale.Citations.Single().Verified.Should().BeFalse();
        stale.Reasons.Should().Equal(EditReason.CitationNotFound, EditReason.UnsupportedNumber);
        current.Verdict.Should().Be(EditVerdict.Ok, "the loose match removes the struck-through span");
    }

    [Fact]
    public void RemovedLines_SupportADelete_ButNotNewText()
    {
        var removed = Cite("Starter: $12/mo for up to 3 seats.");

        var delete = Single(Patch(new PatchEdit(PatchOp.Delete, "b2", null, [removed])));
        var replace = Single(Patch(Replace("b2", "Acme's Starter plan is $12.", removed)));
        var marked = Single(Patch(Replace("b2", "Acme's Starter plan is $12.", Cite("-Starter: $12/mo for up to 3 seats."))));
        var paired = Single(Patch(Replace("b2", "Starter went from $12 to $15.",
            Cite("-Starter: $12/mo for up to 3 seats.\n+Starter: $15/mo for up to 3 seats."))));

        delete.Verdict.Should().Be(EditVerdict.Ok);
        replace.Reasons.Should().Equal(EditReason.CitationNotFound, EditReason.UnsupportedNumber);
        marked.Reasons.Should().Equal(EditReason.CitationNotFound, EditReason.UnsupportedNumber);
        paired.Citations.Single().Verified.Should().BeTrue();
        paired.Reasons.Should().Equal(new[] { EditReason.UnsupportedNumber }, "$12 is only in the removed line, and b2 had no $12");
    }

    [Fact]
    public void LineMarkers_AreOnlyStripped_ForSourcesWithADiff()
    {
        var context = Context(source: Source("Starter: $15/mo for up to 3 seats.", diff: null));

        var edit = _validator.Validate(Patch(Replace("b2", "Acme has two plans.", Cite("+Starter: $15/mo for up to 3 seats."))), context)
            .Edits.Single();

        edit.Citations.Single().Verified.Should().BeFalse("without a diff, a + is part of the quote");
    }

    [Fact]
    public void QuoteOfATableRow_WithoutItsPipes_Verifies()
    {
        var context = Context(source: Source("| Plan | Price |\n|---|---|\n| **Starter** | $15 |"));

        var edit = _validator.Validate(Patch(Replace("b3", NewTable, Cite("Starter $15"), Cite("| Starter | $15 |"))), context).Edits.Single();

        edit.Citations.Select(c => c.Verified).Should().Equal(true, true);
    }

    [Fact]
    public void CurlyQuotesAndDashes_InTheSource_MatchStraightOnes()
    {
        var context = Context(source: Source("The “Team” plan — $49 – now includes SSO."));

        var edit = _validator.Validate(Patch(Replace("b2", "Acme's \"Team\" plan now includes SSO.",
            Cite("The \"Team\" plan - $49 - now includes SSO"))), context).Edits.Single();

        edit.Verdict.Should().Be(EditVerdict.Ok);
    }

    [Fact]
    public void UpstreamCitation_ResolvesToTheSection()
    {
        var edit = Single(Patch(Replace("b2", "Acme sells developer tools to 1,200 teams on two plans.",
            Cite("Acme sells **developer tools** to 1,200 teams.", "u1"))));

        edit.Verdict.Should().Be(EditVerdict.Ok);
        edit.Citations.Single().Should().Be(new ResolvedCitation("u1", "Acme overview", "Acme sells **developer tools** to 1,200 teams.",
            null, null, UpstreamId, null, null, true));
    }

    [Fact]
    public void SummarizedSource_VerifiesAgainstItsFullText()
    {
        var source = Source(text: "[...]\nTeam: $49/mo\n[...]") with { FullText = SourceText, };
        var context = Context(source: source with { Summarized = true });

        var edit = _validator.Validate(Patch(Replace("b3", NewTable, Cite("Starter: $15/mo for up to 3 seats."))), context).Edits.Single();

        edit.Verdict.Should().Be(EditVerdict.Ok);
    }

    [Fact]
    public void NewNumber_NotInTheOldBlockOrAVerifiedQuote_IsFlaggedUnsupportedNumber()
    {
        var invented = NewTable.Replace("20 seats", "25 seats");

        var edit = Single(Patch(Replace("b3", invented, Cite("Starter: $15/mo for up to 3 seats."))));

        edit.Verdict.Should().Be(EditVerdict.Flagged);
        edit.Reasons.Should().Equal(EditReason.UnsupportedNumber);
    }

    [Fact]
    public void NumberOnlyInAnUnverifiedQuote_IsUnsupported()
    {
        var edit = Single(Patch(Replace("b3", NewTable, Cite("Starter: $15/month for 3 seats"))));

        edit.Reasons.Should().Equal(EditReason.CitationNotFound, EditReason.UnsupportedNumber);
    }

    [Theory]
    [InlineData("Acme serves 1200 teams.", "Acme sells **developer tools** to 1,200 teams.", "thousands separators are ignored")]
    [InlineData("Starter now costs $15.00.", "Starter: $15/mo for up to 3 seats.", "trailing decimal zeros are ignored")]
    [InlineData("1. Starter costs $15.\n2. See [the 2026 page](https://acme.example/2026/pricing?v=7).", "Starter: $15/mo for up to 3 seats.", "list markers and link destinations aren't figures")]
    public void NumberComparison_IsCanonical(string markdown, string quote, string because)
    {
        var key = quote.StartsWith("Acme", StringComparison.Ordinal) ? "u1" : "s1";
        var withYear = markdown.Contains("2026") ? Source(SourceText + "\nUpdated for 2026.") : Source();

        var edit = _validator.Validate(Patch(Replace("b2", markdown, Cite(quote, key), Cite("Updated for 2026."))), Context(source: withYear))
            .Edits.Single();

        edit.Reasons.Should().NotContain(EditReason.UnsupportedNumber, because);
    }

    [Theory]
    [InlineData("Prices fell -5% this year.", "Prices rose 5% this year.", true, "the sign differs")]
    [InlineData("Prices fell \u22125% this year.", "Prices rose 5% this year.", true, "a minus sign counts as a sign")]
    [InlineData("Starter costs \u20ac15.", "Starter: $15/mo for up to 3 seats.", true, "the currency differs")]
    [InlineData("It needs Go 1.10.", "It needs Go 1.1 or later.", true, "a version's trailing zero matters")]
    [InlineData("Starter costs 15 dollars.", "Starter: $15/mo for up to 3 seats.", false, "dropping the currency symbol isn't a new figure")]
    [InlineData("Starter costs $15.00.", "Starter: $15/mo for up to 3 seats.", false, "two-decimal money zeros are ignored")]
    [InlineData("Released on October 28, 2026.", "Released 2026-10-28.", false, "a date's hyphens aren't signs")]
    public void Numbers_KeepTheirSignCurrencyAndDecimals(string markdown, string quote, bool unsupported, string because)
    {
        var context = Context(source: Source(SourceText + "\nPrices rose 5% this year.\nIt needs Go 1.1 or later.\nReleased 2026-10-28."));

        var edit = _validator.Validate(Patch(Replace("b2", markdown, Cite(quote))), context).Edits.Single();

        edit.Citations.Single().Verified.Should().BeTrue();
        edit.Reasons.Contains(EditReason.UnsupportedNumber).Should().Be(unsupported, because);
    }

    [Fact]
    public void LaterEditOnAReplacedOrDeletedBlock_IsDroppedDuplicateBlock()
    {
        var cite = Cite("Enterprise: contact sales.");
        var result = _validator.Validate(Patch(
            Replace("b3", NewTable, cite),
            Replace("b3", NewTable.Replace("20", "25"), cite),
            new PatchEdit(PatchOp.InsertAfter, "b3", "Enterprise: contact sales.", [cite]),
            new PatchEdit(PatchOp.Delete, "b2", null, [cite]),
            new PatchEdit(PatchOp.InsertBefore, "b2", "Enterprise: contact sales.", [cite]),
            new PatchEdit(PatchOp.Delete, "b3", null, [cite])), Context());

        result.Edits.Select(e => e.Verdict).Should().Equal(
            EditVerdict.Flagged, EditVerdict.Dropped, EditVerdict.Ok, EditVerdict.Ok, EditVerdict.Dropped, EditVerdict.Dropped);
        result.Edits.Where(e => e.Verdict == EditVerdict.Dropped).Should().AllSatisfy(e => e.Reasons.Should().Equal(EditReason.DuplicateBlock));
    }

    [Fact]
    public void InsertNextToABlockDeletedLaterInThePatch_IsDuplicateBlock()
    {
        var cite = Cite("Enterprise: contact sales.");
        var result = _validator.Validate(Patch(
            new PatchEdit(PatchOp.InsertAfter, "b2", "Enterprise: contact sales.", [cite]),
            new PatchEdit(PatchOp.InsertBefore, "b3", "Enterprise: contact sales.", [cite]),
            new PatchEdit(PatchOp.Delete, "b2", null, [cite]),
            Replace("b3", NewTable, Cite("Starter: $15/mo for up to 3 seats.")),
            new PatchEdit(PatchOp.Delete, "b3", null, [cite])), Context());

        result.Edits.Select(e => e.Verdict).Should().Equal(
            EditVerdict.Dropped, EditVerdict.Ok, EditVerdict.Ok, EditVerdict.Ok, EditVerdict.Dropped);
        result.Edits[0].Reasons.Should().Equal(EditReason.DuplicateBlock);
        result.Edits[4].Reasons.Should().Equal(EditReason.DuplicateBlock);
    }

    [Fact]
    public void ADroppedEdit_DoesNotMakeTheNextOneADuplicate()
    {
        var result = _validator.Validate(Patch(
            Replace("b3", " ", Cite("Starter: $15/mo for up to 3 seats.")),
            Replace("b3", NewTable, Cite("Starter: $15/mo for up to 3 seats."))), Context());

        result.Edits.Select(e => e.Verdict).Should().Equal(EditVerdict.Dropped, EditVerdict.Ok);
    }

    [Fact]
    public void Insert_NeedsEveryNumberInAQuote()
    {
        var edit = Single(Patch(new PatchEdit(PatchOp.InsertAfter, "b3", "Enterprise starts at $99.", [Cite("Enterprise: contact sales.")])));

        edit.Reasons.Should().Equal(EditReason.UnsupportedNumber);
    }

    [Fact]
    public void BlockOfAnotherPartOfTheDocument_IsDroppedOutsideSection()
    {
        var edit = Single(Patch(Replace("h-team", "## People", Cite("Starter: $15/mo for up to 3 seats."))));

        edit.Verdict.Should().Be(EditVerdict.Dropped);
        edit.Reasons.Should().Equal(EditReason.OutsideSection);
    }

    [Fact]
    public void UnknownBlock_IsDropped()
    {
        var edit = Single(Patch(new PatchEdit(PatchOp.Delete, "b404", null, [Cite("Enterprise: contact sales.")])));

        edit.Verdict.Should().Be(EditVerdict.Dropped);
        edit.Reasons.Should().Equal(EditReason.UnknownBlock);
    }

    [Theory]
    [InlineData(PatchOp.Replace, null)]
    [InlineData(PatchOp.InsertAfter, "  \n")]
    public void MissingMarkdown_IsDroppedEmptyMarkdown(PatchOp op, string? markdown)
    {
        var edit = Single(Patch(new PatchEdit(op, "b2", markdown, [Cite("Enterprise: contact sales.")])));

        edit.Verdict.Should().Be(EditVerdict.Dropped);
        edit.Reasons.Should().Equal(EditReason.EmptyMarkdown);
    }

    [Theory]
    [InlineData(PatchOp.InsertBefore, "b2", true)] // the first block after the leading heading (C8)
    [InlineData(PatchOp.InsertBefore, "b1", false)] // never above the section's title
    [InlineData(PatchOp.InsertAfter, "b3", true)]
    [InlineData(PatchOp.InsertAfter, "b1", false)]
    [InlineData(PatchOp.InsertBefore, "b3", false)]
    [InlineData(PatchOp.Replace, "b3", false)]
    [InlineData(PatchOp.Delete, "b1", false)]
    public void AddItems_OnlyInsertsAtTheEnds(PatchOp op, string block, bool allowed)
    {
        var markdown = op == PatchOp.Delete ? null : "- Enterprise: contact sales.";
        var edit = _validator.Validate(Patch(new PatchEdit(op, block, markdown, [Cite("Enterprise: contact sales.")])),
            Context(SectionMode.AddItems)).Edits.Single();

        if (allowed)
            edit.Verdict.Should().Be(EditVerdict.Ok);
        else
            edit.Reasons.Should().Equal(EditReason.OpNotAllowed);
    }

    [Fact]
    public void Watch_AllowsNoEdits()
    {
        var result = _validator.Validate(Patch(Replace("b3", NewTable, Cite("Starter: $15/mo for up to 3 seats."))), Context(SectionMode.Watch));

        result.Edits.Single().Reasons.Should().Equal(EditReason.OpNotAllowed);
        result.Changed.Should().BeFalse();
    }

    [Fact]
    public void EditsPastTheLimit_AreDroppedTooManyEdits()
    {
        var validator = new PatchValidator(Options.Create(new PatchValidatorOptions { MaxEdits = 2 }));
        var insert = new PatchEdit(PatchOp.InsertAfter, "b3", "Enterprise: contact sales.", [Cite("Enterprise: contact sales.")]);

        var result = validator.Validate(Patch(insert, insert, insert with { Block = "nope" }), Context());

        result.Edits.Select(e => e.Verdict).Should().Equal(EditVerdict.Ok, EditVerdict.Ok, EditVerdict.Dropped);
        result.Edits[2].Reasons.Should().Equal(EditReason.TooManyEdits, EditReason.UnknownBlock);
        result.Changed.Should().BeTrue();
    }

    [Fact]
    public void DeletingMostOfTheSection_IsALargeDeletion()
    {
        var result = _validator.Validate(Patch(
            new PatchEdit(PatchOp.Delete, "b3", null, [Cite("Enterprise: contact sales.")])), Context());

        result.LargeDeletion.Should().BeTrue();
        result.Edits.Single().Verdict.Should().Be(EditVerdict.Ok, "the flag is patch-level; the edit itself is fine");
    }

    [Fact]
    public void ReplacingABlockWithMuchLessText_IsALargeDeletion()
    {
        var result = _validator.Validate(Patch(Replace("b3", "| Plan |\n|---|\n| Team |", Cite("Team: $49/mo for up to 20 seats."))), Context());

        result.LargeDeletion.Should().BeTrue();
    }

    [Fact]
    public void SmallChangesAndDroppedEdits_AreNotALargeDeletion()
    {
        var result = _validator.Validate(Patch(
            Replace("b3", NewTable, Cite("Starter: $15/mo for up to 3 seats.")),
            new PatchEdit(PatchOp.Delete, "h-team", null, [Cite("Enterprise: contact sales.")])), Context());

        result.LargeDeletion.Should().BeFalse();
    }

    [Fact]
    public void UnchangedPatch_HasNoEdits_EvenIfTheModelSentSome()
    {
        var result = _validator.Validate(new BlockPatch(false, " Nothing relevant changed. ", [Replace("b2", "x", Cite("Enterprise: contact sales."))]), Context());

        result.Should().BeEquivalentTo(new ValidatedPatch(false, "Nothing relevant changed.", [], false));
    }

    [Fact]
    public void OnlyDroppedEdits_MeansNoChange()
    {
        var result = _validator.Validate(Patch(Replace("b404", "x", Cite("Enterprise: contact sales."))), Context());

        result.Changed.Should().BeFalse();
        result.Edits.Should().ContainSingle().Which.Verdict.Should().Be(EditVerdict.Dropped);
    }

    [Fact]
    public void LongSummaryAndQuote_AreCut()
    {
        var quote = "Starter: $15/mo for up to 3 seats." + new string(' ', 600);
        var result = _validator.Validate(new BlockPatch(true, new string('s', 400), [Replace("b3", NewTable, Cite(quote))]), Context());

        result.Summary.Should().HaveLength(BlockPatchSchema.MaxSummaryLength);
        var citation = result.Edits.Single().Citations.Single();
        citation.Quote.Should().HaveLength(BlockPatchSchema.MaxQuoteLength);
        citation.Verified.Should().BeTrue();
    }

    [Fact]
    public void DuplicateBlockIds_InTheContext_DoNotThrow()
    {
        var blocks = DefaultBlocks().Append(Block("b2", "paragraph", "A duplicate.")).ToList();

        var result = _validator.Validate(Patch(Replace("b3", NewTable, Cite("Starter: $15/mo for up to 3 seats."))), Context(blocks: blocks));

        result.Edits.Single().Verdict.Should().Be(EditVerdict.Ok);
    }

    private ValidatedEdit Single(BlockPatch patch) => _validator.Validate(patch, Context()).Edits.Should().ContainSingle().Subject;
}
