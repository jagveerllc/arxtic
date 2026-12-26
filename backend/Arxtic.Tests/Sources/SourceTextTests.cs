using Arxtic.Application.Sources;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Sources;

public class SourceTextTests
{
    [Fact]
    public void Clean_NormalizesLineEndingsTrailingSpaceAndBlankLines()
    {
        var text = "  # Title  \r\n\r\n\r\n\r\nFirst line\t \rSecond line\n\n\n  indented code\n\n";

        SourceText.Clean(text).Should().Be("  # Title\n\nFirst line\nSecond line\n\n  indented code");
    }

    [Fact]
    public void Clean_DropsInvisibleCharactersAndMakesNonBreakingSpacesPlain()
    {
        var text = "Pri​ce­: $10 / month﻿\u0007";

        SourceText.Clean(text).Should().Be("Price: $10 / month");
    }

    [Theory]
    [InlineData("“Quoted” and ‘single’", "\"Quoted\" and 'single'")]
    [InlineData("2020–2024 — done", "2020-2024 - done")]
    [InlineData("a b c d", "a b c d")]
    [InlineData("  many   spaces\n\nand\tlines  ", "many spaces and lines")]
    [InlineData("ﬁle ① Ａ", "file 1 A")] // NFKC: ligature, circled digit, full-width letter
    public void NormalizeForHash_FollowsTheC2Steps(string input, string expected)
    {
        SourceText.NormalizeForHash(input).Should().Be(expected);
    }

    [Fact]
    public void Hash_IgnoresWhitespaceQuoteAndDashVariants_ButNotWords()
    {
        var hash = SourceText.Hash("Pro plan: “$20” — per month");

        SourceText.Hash("Pro plan:  \"$20\"\n- per month").Should().Be(hash);
        SourceText.Hash("Pro plan: \"$25\" - per month").Should().NotBe(hash);
        hash.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void Hash_OfNothing_IsTheHashOfTheEmptyString()
    {
        SourceText.Hash(null).Should().Be("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
        SourceText.Clean(null).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Last edited 19 days ago.", "Last edited 20 days ago.")]
    [InlineData("Updated 3h ago", "Updated 5 min. ago")]
    [InlineData("Posted an hour ago", "Posted a few minutes ago")]
    [InlineData("Status: updated just now", "Status: updated yesterday")]
    [InlineData("The *new* plan", "The new plan")]
    [InlineData("The **Pro** tier", "The __Pro__ tier")]
    [InlineData("Read _the guide_ first", "Read the guide first")]
    public void SameExceptNoise_IgnoresRelativeTimesAndEmphasis(string before, string after) =>
        SourceText.SameExceptNoise(before, after).Should().BeTrue();

    [Theory]
    [InlineData("Pro: $10 a month", "Pro: $12 a month")]
    [InlineData("12 comments", "13 comments")]
    [InlineData("Released 3 days ago: v1.2", "Released 3 days ago: v1.3")]
    [InlineData("Use snake_case names", "Use snakecase names")]
    [InlineData("* one\n* two", "* one\n* three")]
    [InlineData("Ships in 3 days", "Ships in 2 days")]
    public void SameExceptNoise_StillSeesRealChanges(string before, string after) =>
        SourceText.SameExceptNoise(before, after).Should().BeFalse();
}
