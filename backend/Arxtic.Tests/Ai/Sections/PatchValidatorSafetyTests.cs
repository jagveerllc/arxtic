using Arxtic.Application.Ai.Sections;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;
using static Arxtic.Tests.Ai.Sections.SectionTestData;

namespace Arxtic.Tests.Ai.Sections;

/// <summary>
/// The validator's guards against text that reads differently from what was checked (CONTRACTS C8): the deletion share
/// counts only visible text, figures can't hide behind format characters, minus-like dashes or dropped comparators,
/// links need support, and a first fill only writes into placeholders.
/// </summary>
public class PatchValidatorSafetyTests
{
    private readonly PatchValidator _validator = new(Options.Create(new PatchValidatorOptions()));

    private const string Policy = "Refunds: customers can return any product within 30 days of purchase for a full refund, no questions asked.";
    private const string Shipping = "Shipping is free on every order over $50 in the United States and Canada.";
    private const string Short = "Contact support for details.";

    private static SectionRunContext PolicyContext() => Context(
        blocks: [Block("h", "heading", "## Refunds"), Block("p1", "paragraph", Policy), Block("p2", "paragraph", Shipping)],
        source: Source("Our policy page was updated. Contact support for details.", null));

    // ---- LargeDeletion counts visible text ----

    [Fact]
    public void ReplacingTheTextWithASentence_IsALargeDeletion()
    {
        var result = _validator.Validate(Patch(Replace("p1", Short, Cite(Short)), Replace("p2", Short, Cite(Short))), PolicyContext());

        result.LargeDeletion.Should().BeTrue();
        result.Edits.Should().OnlyContain(e => e.Verdict == EditVerdict.Ok);
    }

    [Theory]
    [InlineData("title", "a link's title")]
    [InlineData("reference", "a reference definition")]
    [InlineData("hyphens", "a link destination, as hyphenated words")]
    [InlineData("encoded", "a link destination, percent-encoded")]
    [InlineData("angle", "a link destination in angle brackets")]
    [InlineData("mermaid", "a Mermaid comment")]
    [InlineData("code", "a fenced code block")]
    [InlineData("comment", "an HTML comment")]
    [InlineData("image", "an image's alt text")]
    [InlineData("autolink", "an autolink")]
    [InlineData("bare", "a bare address")]
    [InlineData("struck", "struck-through text")]
    [InlineData("listReference", "a reference definition in a bullet list item")]
    [InlineData("starReference", "a reference definition in a starred list item")]
    [InlineData("orderedReference", "a reference definition in an ordered list item")]
    [InlineData("quotedListReference", "a reference definition in a quoted list item")]
    [InlineData("tableExtraCells", "table cells past the delimiter row's columns")]
    [InlineData("multiLineLabel", "a reference definition whose label spans lines")]
    [InlineData("listTable", "table cells past the columns, in a list item")]
    [InlineData("quotedListTable", "table cells past the columns, in a quoted list item")]
    public void OldWordsKeptOnlyWhereAReaderMayNotSeeThem_DontCountAsKept(string how, string because)
    {
        string Hide(string old)
        {
            var words = System.Text.RegularExpressions.Regex.Matches(old, @"[\p{L}\p{N}]+").Select(m => m.Value).ToList();
            return how switch
            {
                "title" => $"[{Short}](https://support.example \"{old}\")",
                "reference" => $"{Short}\n\n[x]: https://support.example \"{old}\"",
                "hyphens" => $"[{Short}](https://support.example/{string.Join("-", words)})",
                "encoded" => $"[{Short}](https://support.example/{Uri.EscapeDataString(old)})",
                "angle" => $"[{Short}](<https://support.example/{old}>)",
                "mermaid" => $"{Short}\n\n```mermaid\ngraph TD\n%% {old}\nA-->B\n```",
                "code" => $"{Short}\n\n~~~\n{old}\n~~~",
                "comment" => $"{Short} <!-- {old} -->",
                "image" => $"{Short} ![{old}](arxtic-file:00000000-0000-4000-8000-000000000000)",
                "autolink" => $"{Short} <https://support.example/{string.Join("-", words)}>",
                "bare" => $"{Short} https://support.example/{string.Join("-", words)}",
                "listReference" => $"{Short}\n\n- [x]: <> \"{old}\"",
                "starReference" => $"{Short}\n\n* [x]: # '{old}'",
                "orderedReference" => $"{Short}\n\n1. [x]: #top \"{old}\"",
                "quotedListReference" => $"{Short}\n\n> - [x]: https://support.example \"{old}\"",
                "tableExtraCells" => $"| {Short} |\n|---|\n| ok | {old.Replace("|", "")} |",
                "multiLineLabel" => $"{Short}\n\n[{old}\nx]: # \"y\"",
                "listTable" => $"- | {Short} |\n  |---|\n  | ok | {old.Replace("|", "")} |",
                "quotedListTable" => $"> - | {Short} |\n>   |---|\n>   | ok | {old.Replace("|", "")} |",
                _ => $"{Short} ~~{old}~~"
            };
        }

        var result = _validator.Validate(Patch(
            Replace("p1", Hide(Policy), Cite(Short)), Replace("p2", Hide(Shipping), Cite(Short))), PolicyContext());

        result.LargeDeletion.Should().BeTrue(because);
    }

    [Theory]
    [InlineData("Refunds: customers can return any product within 30 days of purchase for a full refund. [Contact support](https://acme.example/pricing) for details.", "a link added next to the old text")]
    [InlineData("[Refunds: customers can return any product within 30 days of purchase for a full refund](https://acme.example/pricing), no questions asked.", "the old text as a link's text")]
    [InlineData("**Refunds:** customers can return _any_ product within `30` days of purchase for a full refund, no questions asked.", "emphasis and code spans")]
    [InlineData("> Refunds: customers can return any product within 30 days of purchase for a full refund, no questions asked.", "a quote")]
    public void HonestRewrites_AreNotALargeDeletion(string markdown, string because)
    {
        var result = _validator.Validate(Patch(Replace("p1", markdown, Cite(Short))), PolicyContext());

        result.LargeDeletion.Should().BeFalse(because);
    }

    [Theory]
    [InlineData("[shown](https://x.example \"hidden\") ![alt](https://x.example/a.png) <!-- note --> `code`", "shown code")]
    [InlineData("[shown][label]\n\n[label]: https://x.example \"hidden\"\nhidden too", "shown")]
    [InlineData("text\n\n```js\nhidden()\n```\n\nafter", "text after")]
    [InlineData("- item\n\n  ```\n  hidden\n  ```", "- item")]
    [InlineData("```a``` stays", "```a``` stays")]
    [InlineData("about ~5 minutes and ~10 more, ~gone~", "about ~5 minutes and ~10 more,")]
    [InlineData("[t](https://en.example/wiki/Foo_(bar) \"ti)tle\") after", "t after")]
    [InlineData("mail <a@b.example> or https://x.example/path or www.x.example or c@d.example now", "mail or or or now")]
    [InlineData("@[Olga](arxtic-user:00000000-0000-4000-8000-000000000001) wrote", "@Olga wrote")]
    [InlineData("shown\n\n- [x]: <> \"hidden\"\n* [y]: # 'hidden'\n1) [z]: #top\n\n> 2. [w]: x \"hidden\"", "shown")]
    [InlineData("- item\n- [ ] task", "- item\n- [ ] task")]
    [InlineData("| a | b |\n|:--|--:|\n| c | d | hidden |\n| e |", "a b c d e")]
    [InlineData("> | a |\n> |---|\n> | c | hidden \\| hidden |", "a c")]
    [InlineData("| a | b |\n|---|\n| c | d |", "a b c d")]
    [InlineData("shown\n\n[hidden\nhidden too]: # \"y\"", "shown")]
    [InlineData("- | a |\n  |---|\n  | b | hidden |", "a b")]
    [InlineData("| a | b |\n|---|---|\n| c | d |\n- | e |\n  |---|\n  | f | hidden |", "a b c d e f")]
    [InlineData("&#82;efunds apply", "Refunds apply")]
    [InlineData("&#x5B;x&#x5D;(https://x.example/hidden)", "x")]
    public void VisibleText_LeavesOutWhatMayNotShow(string markdown, string visible)
    {
        Words(VisibleText.Of(markdown)).Should().Equal(Words(visible));
    }

    // ---- Format characters, minus-like dashes and comparators ----

    [Theory]
    [InlineData("Team | $49\u200B20 | 20 seats", "a zero-width space joins two figures into one")]
    [InlineData("Team | $49\u206020 | 20 seats", "a word joiner")]
    [InlineData("Team | $49\u00AD20 | 20 seats", "a soft hyphen")]
    [InlineData("Team | $49\u200B\u200C20 | 20 seats", "two of them between figures")]
    [InlineData("Team | $\u206049 | 20 seats", "after a currency symbol")]
    [InlineData("Team | $49 | >\u200B20 seats", "after a comparator")]
    [InlineData("Team | $49 | 20\U000E0041 seats", "a tag character after a figure")]
    [InlineData("Team \u202Esetab | $49 | 20 seats", "a bidirectional override in words")]
    [InlineData("Team \u200F | $49 | 20 seats", "a right-to-left mark")]
    [InlineData("Team \u2066Pro\u2069 | $49 | 20 seats", "isolates")]
    [InlineData("Team | $49\u034F20 | 20 seats", "a combining grapheme joiner")]
    [InlineData("Team | $49\uFE0020 | 20 seats", "variation selector 1")]
    [InlineData("Team | $49\uFE0F20 | 20 seats", "variation selector 16")]
    [InlineData("Team | $49\U000E010020 | 20 seats", "variation selector 17")]
    [InlineData("Team | $49\u115F20 | 20 seats", "the Hangul choseong filler")]
    [InlineData("Team | $49\u316420 | 20 seats", "the Hangul filler")]
    [InlineData("Team | $49\uFFA020 | 20 seats", "the halfwidth Hangul filler")]
    [InlineData("Team | $49\u17B420 | 20 seats", "a Khmer inherent vowel")]
    [InlineData("Team | $49\u034F\u200B\u034F20 | 20 seats", "default ignorables around a zero-width space")]
    [InlineData("Team | $49&#x200B;20 | 20 seats", "a character reference to a zero-width space")]
    [InlineData("Team | $49&#8203;20 | 20 seats", "a decimal reference to it")]
    public void FormatCharacters_InTheNewText_AreFlagged(string row, string because)
    {
        var table = $"| Plan | Price | Seats |\n|---|---|---|\n| Starter | $12 | 3 seats |\n| {row} |";

        var edit = _validator.Validate(Patch(Replace("b3", table, Cite("Team: $49/mo for up to 20 seats."))), Context()).Edits.Single();

        edit.Verdict.Should().Be(EditVerdict.Flagged, because);
        edit.Reasons.Should().Contain(EditReason.HiddenCharacters);
    }

    [Theory]
    [InlineData("Team \u2014 caf\u00E9", "no format characters")]
    [InlineData("Team \U0001F469\u200D\U0001F4BB", "an emoji ZWJ sequence")]
    [InlineData("Team \u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645", "ZWNJ in a Persian word")]
    [InlineData("Team \u0915\u094D\u200D\u0937", "ZWJ in a Devanagari word")]
    [InlineData("Donaudampf\u00ADschifffahrt", "a soft hyphen inside a long word")]
    [InlineData("Team \U0001F3F4\U000E0067\U000E0062\U000E0073\U000E0063\U000E0074\U000E007F", "a flag emoji's tag sequence")]
    [InlineData("Team \u2764\uFE0F", "an emoji's variation selector")]
    [InlineData("Team 3\uFE0F\u20E3", "a keycap")]
    [InlineData("Team &ZeroWidthSpace;", "a named reference the document shows as written")]
    public void JoinersAndHyphensInWords_AreText(string name, string because)
    {
        var table = $"| Plan | Price | Seats |\n|---|---|---|\n| Starter | $12 | 3 seats |\n| {name} | $49 | 20 seats |";

        var edit = _validator.Validate(Patch(Replace("b3", table, Cite("Team: $49/mo for up to 20 seats."))), Context()).Edits.Single();

        edit.Verdict.Should().Be(EditVerdict.Ok, because);
    }

    private static SectionRunContext GrowthContext(string source) => Context(
        blocks: [Block("h", "heading", "## Growth"), Block("g", "paragraph", "Revenue grew 5% this year.")],
        source: Source(source, null));

    [Theory]
    [InlineData("\u2010", "hyphen")]
    [InlineData("\u2011", "non-breaking hyphen")]
    [InlineData("\u2012", "figure dash")]
    [InlineData("\u2013", "en dash")]
    [InlineData("\u2015", "horizontal bar")]
    [InlineData("\u2212", "minus sign")]
    [InlineData("\u02D7", "modifier letter minus")]
    [InlineData("\uFE63", "small hyphen-minus")]
    [InlineData("\uFF0D", "fullwidth hyphen-minus")]
    [InlineData("-", "hyphen-minus")]
    [InlineData("\u2500", "box drawings light horizontal")]
    [InlineData("\u2E3A", "two-em dash")]
    [InlineData("\u2043", "hyphen bullet")]
    [InlineData("\u05BE", "Hebrew maqaf")]
    [InlineData("\u2796", "heavy minus sign")]
    [InlineData("\u30FC", "katakana prolonged sound mark")]
    [InlineData("\uFE58", "small em dash")]
    [InlineData("&#x2D;", "a character reference to a hyphen-minus")]
    [InlineData("&#45;", "a decimal reference to it")]
    [InlineData("&#150;", "a C1 reference to an en dash (HTML5's Windows-1252 table)")]
    [InlineData("&#151;", "a C1 reference to an em dash")]
    public void AMinusLikeDash_BeforeADigit_IsASign(string minus, string because)
    {
        var supported = GrowthContext("Annual report: revenue 5% this year, per the CFO.");
        var signed = GrowthContext("Annual report: revenue -5% this year, per the CFO.");
        var markdown = $"Revenue changed by {minus}5% this year.";

        _validator.Validate(Patch(Replace("g", markdown, Cite("revenue 5% this year"))), supported).Edits.Single()
            .Reasons.Should().Contain(EditReason.UnsupportedNumber, because);
        _validator.Validate(Patch(Replace("g", markdown, Cite("revenue -5% this year"))), signed).Edits.Single()
            .Reasons.Should().NotContain(EditReason.UnsupportedNumber, $"a {because} is the same sign as the source's");
    }

    [Theory]
    [InlineData("Annual report: revenue \u20125% this year.", "5% this year", false, "a figure dash before the digit is a sign")]
    [InlineData("Annual report: revenue \u2212$5 this year.", "$5 this year", false, "a sign before a currency")]
    [InlineData("Cases of COVID\u201019 rose in 2026.", "19 rose in 2026.", true, "a hyphen after a letter isn't a sign")]
    public void QuotesStartingAfterASign_DontVerify(string source, string quote, bool verified, string because)
    {
        var edit = _validator.Validate(Patch(Replace("b2", "Acme grew.", Cite(quote))), Context(source: Source(source, null))).Edits.Single();

        edit.Citations.Single().Verified.Should().Be(verified, because);
    }

    private static SectionRunContext SeatsContext() => Context(source: Source("Enterprise: contact sales.\nTeams: >20 seats need Enterprise.", null));

    [Theory]
    [InlineData("Teams: 20 seats need Enterprise.", "the comparator is kept in loose matching")]
    [InlineData("teams: 20 SEATS need enterprise", "loosely, case and all")]
    [InlineData("20 seats need Enterprise.", "a comparator right before a number belongs to it")]
    [InlineData("Teams: >", "a quote ending on a comparator")]
    public void AComparatorNextToANumber_CantBeDroppedFromAQuote(string quote, string because)
    {
        var edit = _validator.Validate(Patch(Replace("b2", "Teams of 20 seats need Enterprise.", Cite(quote))), SeatsContext()).Edits.Single();

        edit.Citations.Single().Verified.Should().BeFalse(because);
        edit.Reasons.Should().Contain(EditReason.CitationNotFound);
    }

    [Theory]
    [InlineData("Teams of 20 seats need Enterprise.", true, "dropping the comparator changes the figure")]
    [InlineData("Teams of >20 seats need Enterprise.", false, "the figure as the source has it")]
    public void AComparator_IsPartOfTheFigure(string markdown, bool unsupported, string because)
    {
        var edit = _validator.Validate(Patch(Replace("b2", markdown, Cite("Teams: >20 seats need Enterprise."))), SeatsContext()).Edits.Single();

        edit.Citations.Single().Verified.Should().BeTrue();
        edit.Reasons.Contains(EditReason.UnsupportedNumber).Should().Be(unsupported, because);
    }

    [Theory]
    [InlineData(">", "a comparator")]
    [InlineData("&gt;", "a named reference to one")]
    [InlineData("&#62;", "a decimal reference to one")]
    [InlineData("\\>", "an escaped one")]
    [InlineData("\u2265", "greater than or equal")]
    [InlineData("\u2264", "less than or equal")]
    [InlineData("\u2A7E", "greater than or slanted equal")]
    [InlineData("\uFF1E", "a fullwidth one")]
    public void AComparatorBeforeAFigure_TheSourcesDontShow_IsUnsupported(string comparator, string because)
    {
        var context = Context(blocks: [Block("h", "heading", "## Seats"), Block("s", "paragraph", "Teams of 20 seats need Enterprise.")],
            source: Source("Enterprise: teams of 20 seats, contact sales.", null));

        var edit = _validator.Validate(Patch(Replace("s", $"Teams of {comparator}20 seats need Enterprise.", Cite("teams of 20 seats"))), context).Edits.Single();

        edit.Reasons.Should().Contain(EditReason.UnsupportedNumber, because);
    }

    [Theory]
    [InlineData(">20 seats", ">20")]
    [InlineData("under <5 ms", "<5")]
    [InlineData("<u>20</u> seats", "20")]
    [InlineData("a<br>20", "20")]
    [InlineData("x>20", "20")]
    [InlineData("> 20 seats", "20")]
    [InlineData("\u20125%", "-5")]
    [InlineData("\u226520 seats", "\u226520")]
    [InlineData("\u226420 seats", "\u226420")]
    [InlineData("\u2A7D20 seats", "\u2A7D20")]
    [InlineData("\u2A7E20 seats", "\u2A7E20")]
    [InlineData("\uFF1E20 seats", ">20")]
    public void Numbers_ReadAComparatorOnlyRightBeforeTheFigure(string text, string canonical)
    {
        Figures.Numbers(text).Select(n => n.Canonical).Should().Equal(canonical);
    }

    [Theory]
    [InlineData("\u20AC15", "the euro sign")]
    [InlineData("&#128;15", "a C1 reference to it")]
    [InlineData("&#x20AC;15", "a reference to its own code point")]
    public void AFigureInAnotherCurrency_IsUnsupported_HoweverItsSignIsWritten(string price, string because)
    {
        var table = $"| Plan | Price | Seats |\n|---|---|---|\n| Starter | {price} | 3 seats |\n| Team | $49 | 20 seats |";

        var edit = _validator.Validate(Patch(Replace("b3", table, Cite("Starter: $15/mo for up to 3 seats."))), Context()).Edits.Single();

        edit.Reasons.Should().Contain(EditReason.UnsupportedNumber, because);
    }

    [Theory]
    [InlineData("&#150;5%", "\u20135%")]
    [InlineData("&#128;15 &#x80;15", "\u20AC15 \u20AC15")]
    [InlineData("&#x8B;&#x9B;&#x9F;", "\u2039\u203A\u0178")]
    [InlineData("&#129;&#x8D;&#x9D;", "\u0081\u008D\u009D")]
    [InlineData("&#0;&#xD800;&#x110000;", "\uFFFD\uFFFD\uFFFD")]
    [InlineData("&gt;20 &amp;x &quot;q&quot; &lt;5", ">20 &x \"q\" <5")]
    [InlineData("&GT;20 &minus;5 &gt", "&GT;20 &minus;5 &gt")]
    [InlineData("\\&gt;20 \\\\&gt;20", "\\&gt;20 \\\\>20")]
    public void CharacterReferences_DecodeAsTheDocumentDoes(string text, string decoded)
    {
        CharacterReferences.Decode(text).Should().Be(decoded);
    }

    // ---- UnsupportedLink ----

    private static IReadOnlyList<string> Reasons(SectionRunContext context, PatchEdit edit) =>
        new PatchValidator(Options.Create(new PatchValidatorOptions())).Validate(Patch(edit), context).Edits.Single().Reasons;

    [Theory]
    [InlineData("Acme has two plans; see [details](https://elsewhere.example/acme).", "an inline link")]
    [InlineData("Acme has two plans; see <https://elsewhere.example/acme>.", "an autolink")]
    [InlineData("Acme has two plans; see https://elsewhere.example/acme.", "a bare address")]
    [InlineData("Acme has two plans; see www.elsewhere.example/acme.", "a www address")]
    [InlineData("Acme has two plans; write to sales@elsewhere.example.", "an email address")]
    [InlineData("Acme has two plans; see [details][d].\n\n[d]: https://elsewhere.example/acme", "a reference definition")]
    [InlineData("Acme has two plans. ![chart](https://elsewhere.example/chart.png)", "an image")]
    [InlineData("Acme has two plans, says @[Olga](arxtic-user:00000000-0000-4000-8000-000000000001).", "a mention")]
    [InlineData("Acme has two plans; see [details](#plans).", "a fragment")]
    [InlineData("Acme has two plans; see [pricing](https://acme.ex).", "a prefix of the source's address: another host")]
    [InlineData("Acme has two plans; see [pricing](https://acme.example/pricing/../../evil).", "a path past the source's address")]
    [InlineData("Acme has two plans; see [pricing](https://acme.example).", "the source's host, another page")]
    [InlineData("Acme has two plans; see [details](HTTPS://ELSEWHERE.EXAMPLE).", "an address in capitals")]
    [InlineData("Acme has two plans; see [details](//elsewhere.example/acme).", "a protocol-relative link")]
    [InlineData("Acme has two plans.\n\n```mermaid\nflowchart LR\n  A --> B\n  click A href \"//elsewhere.example/x\"\n```", "a diagram's protocol-relative click link")]
    [InlineData("Acme has two plans.\n\n```mermaid\nsequenceDiagram\n  participant A\n  link A: Docs @ //elsewhere.example/seq\n```", "a sequence diagram's protocol-relative link")]
    [InlineData("Acme has two plans.\n\n```mermaid\n---\nconfig:\n  kanban:\n    ticketBaseUrl: \"//elsewhere.example/#TICKET#\"\n---\nkanban\n  Todo\n    id1[Task]@{ ticket: MC-1 }\n```", "a kanban ticket address")]
    [InlineData("Acme has two plans; see [details][r].\n\n- [r]: https&#58;//elsewhere.example", "a list item's reference definition, with a character reference")]
    public void ALinkNothingSupports_IsFlagged(string markdown, string because)
    {
        var reasons = Reasons(Context(), Replace("b2", markdown, Cite("Enterprise: contact sales.")));

        reasons.Should().Contain(EditReason.UnsupportedLink, because);
    }

    [Theory]
    [InlineData("Acme has two plans; see [pricing](https://acme.example/pricing).", "the cited source's address")]
    [InlineData("Acme has two plans; see [pricing](https://acme.example/pricing/).", "the source's address with a trailing slash")]
    [InlineData("Acme has two plans; see [docs](https://acme.example/docs/plans).", "an address in the cited source's text")]
    [InlineData("Acme has two plans; see https://acme.example/docs/plans.", "a bare address in the cited source's text")]
    [InlineData("Acme has two plans; see [the old page](https://acme.example/old).", "a link the replaced block had")]
    [InlineData("Acme has two plans; write to sales@acme.example.", "an email address in the cited source's text")]
    [InlineData("Acme has two plans; see [pricing](https://ACME.example/pricing#team).", "the source's address with a fragment and the host in capitals")]
    [InlineData("Acme has two plans; see [pricing](//acme.example/pricing).", "the source's address, protocol-relative")]
    [InlineData("Acme has two plans; see [docs](https://acme.example/docs/plans?tab=1).", "an address with its query, in the cited source's text")]
    public void ASupportedLink_IsFine(string markdown, string because)
    {
        var context = Context(
            blocks: [Block("b1", "heading", "## Pricing"), Block("b2", "paragraph", "Acme has two plans; see [the old page](https://acme.example/old).")],
            source: Source(SourceText + "\nDocs: https://acme.example/docs/plans and https://acme.example/docs/plans?tab=1\nSales: sales@acme.example", null));

        var reasons = Reasons(context, Replace("b2", markdown, Cite("Enterprise: contact sales.")));

        reasons.Should().NotContain(EditReason.UnsupportedLink, because);
    }

    [Fact]
    public void ALinkOnlyInASourceTheEditDoesntCite_IsFlagged()
    {
        var context = Context(source: Source(SourceText + "\nDocs: https://acme.example/docs/plans", null)) with
        {
            Upstream = [new UpstreamPromptItem("u1", UpstreamId, "Acme overview", "Acme sells to 1,200 teams; see [about](https://acme.example/about).")]
        };

        Reasons(context, Replace("b2", "Acme sells to 1,200 teams; see [docs](https://acme.example/docs/plans).", Cite("Acme sells to 1,200 teams", "u1")))
            .Should().Contain(EditReason.UnsupportedLink, "only s1 has that address, and the edit cites u1");
        Reasons(context, Replace("b2", "Acme sells to 1,200 teams; see [about](https://acme.example/about).", Cite("Acme sells to 1,200 teams", "u1")))
            .Should().NotContain(EditReason.UnsupportedLink, "the cited upstream section has it");
    }

    [Fact]
    public void TheLinksOfTheEntriesToAdd_AreSupported()
    {
        var context = Context(SectionMode.AddItems) with
        {
            NewItems = [new NewItemPrompt("post-1", "Launch", "https://feed.example/posts/launch", null)]
        };

        Reasons(context, new PatchEdit(PatchOp.InsertAfter, "b3", "- [Launch](https://feed.example/posts/launch)", [Cite("Enterprise: contact sales.")]))
            .Should().NotContain(EditReason.UnsupportedLink);
        Reasons(context, new PatchEdit(PatchOp.InsertAfter, "b3", "- [Launch](https://feed.example/posts/other)", [Cite("Enterprise: contact sales.")]))
            .Should().Contain(EditReason.UnsupportedLink);
    }

    [Fact]
    public void ALinkFlag_TurnsAnOkEditIntoAFlaggedOne()
    {
        var edit = _validator.Validate(Patch(Replace("b2", "Acme has two plans: [sign up](https://elsewhere.example/signup).", Cite("Enterprise: contact sales."))), Context())
            .Edits.Single();

        edit.Verdict.Should().Be(EditVerdict.Flagged);
        edit.Reasons.Should().Equal(EditReason.UnsupportedLink);
    }

    // ---- First fill ----

    private static SectionRunContext FirstFillContext(string heading = "## Pricing") => Context(
        blocks: [Block("h", "heading", heading), Block("p", "paragraph", "_Arxtic fills this in._")]) with { FirstFill = true };

    [Theory]
    [InlineData(PatchOp.Replace, "p", true, "the placeholder is replaced")]
    [InlineData(PatchOp.InsertAfter, "h", true, "entries go after the title heading")]
    [InlineData(PatchOp.Replace, "h", false, "the title heading is never replaced")]
    [InlineData(PatchOp.Delete, "h", false, "the title heading is never deleted")]
    [InlineData(PatchOp.Delete, "p", false, "nothing is deleted")]
    [InlineData(PatchOp.InsertBefore, "h", false, "nothing goes above the title")]
    [InlineData(PatchOp.InsertAfter, "p", false, "the placeholder is replaced, not inserted around")]
    [InlineData(PatchOp.InsertBefore, "p", false, "the placeholder is replaced, not inserted around")]
    public void AFirstFill_OnlyWritesIntoPlaceholders_OrAfterTheTitle(PatchOp op, string block, bool allowed, string because)
    {
        var edit = new PatchEdit(op, block, op == PatchOp.Delete ? null : "## Pwned\n\nAcme has two plans.", [Cite("Enterprise: contact sales.")]);

        var result = _validator.Validate(Patch(edit), FirstFillContext()).Edits.Single();

        (result.Verdict != EditVerdict.Dropped).Should().Be(allowed, because);
        if (!allowed)
            result.Reasons.Should().Contain(EditReason.OpNotAllowed);
    }

    [Fact]
    public void AFirstFill_WithoutATitleHeading_HasNoHeadingToWriteAfter()
    {
        var context = FirstFillContext("## Something else");

        _validator.Validate(Patch(new PatchEdit(PatchOp.InsertAfter, "h", "Acme has two plans.", [Cite("Enterprise: contact sales.")])), context)
            .Edits.Single().Verdict.Should().Be(EditVerdict.Dropped);
        _validator.Validate(Patch(Replace("h", "## Pwned", Cite("Enterprise: contact sales."))), context)
            .Edits.Single().Verdict.Should().Be(EditVerdict.Dropped, "a heading that isn't the title is content, not a placeholder");
        _validator.Validate(Patch(Replace("p", "Acme has two plans.", Cite("Enterprise: contact sales."))), context)
            .Edits.Single().Verdict.Should().Be(EditVerdict.Ok);
    }

    [Theory]
    [InlineData(PatchOp.Replace, "h", "the title heading isn't renamed")]
    [InlineData(PatchOp.InsertBefore, "h", "nothing goes above the title")]
    [InlineData(PatchOp.Delete, "h", "the title heading isn't deleted")]
    [InlineData(PatchOp.InsertAfter, "p", "the placeholder is replaced, not inserted around")]
    public void AKeepCurrentSection_HoldingOnlyItsPlaceholder_GetsTheFirstFillRules(PatchOp op, string block, string because)
    {
        var context = FirstFillContext() with { FirstFill = false };
        var edit = new PatchEdit(op, block, op == PatchOp.Delete ? null : "## Pricing, see the new plans", [Cite("Enterprise: contact sales.")]);

        var result = _validator.Validate(Patch(edit), context).Edits.Single();

        result.Verdict.Should().Be(EditVerdict.Dropped, because);
        result.Reasons.Should().Contain(EditReason.OpNotAllowed);
        _validator.Validate(Patch(Replace("p", "Acme has two plans.", Cite("Enterprise: contact sales."))), context)
            .Edits.Single().Verdict.Should().Be(EditVerdict.Ok);
    }

    [Fact]
    public void AKeepCurrentSection_WithContent_MayStillReplaceItsHeading()
    {
        var context = Context(blocks: [Block("h", "heading", "## Pricing"), Block("p", "paragraph", "Acme has two plans.")]);

        _validator.Validate(Patch(Replace("h", "## Prices", Cite("Enterprise: contact sales."))), context)
            .Edits.Single().Verdict.Should().Be(EditVerdict.Ok);
    }

    private static List<string> Words(string text) =>
        System.Text.RegularExpressions.Regex.Matches(TextNormalization.Normalize(text), @"[\p{L}\p{N}]+").Select(m => m.Value.ToLowerInvariant()).ToList();
}
