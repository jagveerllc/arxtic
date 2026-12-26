using System.Diagnostics;
using Arxtic.Application.Sources;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Sources;

public class UnifiedDiffTests
{
    private static string Lines(int from, int to) => string.Join('\n', Enumerable.Range(from, to - from + 1).Select(i => $"line {i}"));

    [Fact]
    public void SameLines_HaveNoDiff()
    {
        UnifiedDiff.Create("a\nb", "a\nb", 1000).Should().BeNull();
    }

    [Fact]
    public void AChangedLine_IsAHunkWithThreeLinesOfContext()
    {
        var before = Lines(1, 10);
        var after = before.Replace("line 5", "line five");

        UnifiedDiff.Create(before, after, 1000).Should().Be(
            "--- previous\n+++ current\n" +
            "@@ -2,7 +2,7 @@\n line 2\n line 3\n line 4\n-line 5\n+line five\n line 6\n line 7\n line 8\n");
    }

    [Fact]
    public void ChangesFarApart_AreSeparateHunks_AndNearOnesMerge()
    {
        var before = Lines(1, 30);
        var after = before.Replace("line 2\n", "line two\n").Replace("line 25", "line 25b").Replace("line 28", "line 28b");

        var diff = UnifiedDiff.Create(before, after, 5000)!;

        diff.Split('\n').Count(l => l.StartsWith("@@")).Should().Be(2);
        diff.Should().Contain("@@ -1,5 +1,5 @@").And.Contain("@@ -22,9 +22,9 @@");
    }

    [Fact]
    public void AddedLinesAtTheEnd_AndAnEmptyPrevious()
    {
        UnifiedDiff.Create("a\nb", "a\nb\nc", 1000).Should().Be("--- previous\n+++ current\n@@ -1,2 +1,3 @@\n a\n b\n+c\n");
        UnifiedDiff.Create("", "new", 1000).Should().Contain("+new");
    }

    [Fact]
    public void ALongDiff_IsCutAtTheLimit_WithAMarker()
    {
        var before = Lines(1, 5000);
        var after = string.Join('\n', Enumerable.Range(1, 5000).Select(i => i % 3 == 0 ? $"changed {i}" : $"line {i}"));

        var diff = UnifiedDiff.Create(before, after, 20_000)!;

        diff.Length.Should().BeLessThanOrEqualTo(20_000);
        diff.Should().EndWith("... diff truncated ...\n");
        diff.Split('\n').Where(l => l.Length > 0).Should().OnlyContain(l => !l.StartsWith("line 4999"));
    }

    [Fact]
    public void WhenMostLinesDiffer_TheDiffIsASummary()
    {
        var before = Lines(1, 100);
        var after = string.Join('\n', Enumerable.Range(1, 120).Select(i => $"new {i}")) + "\n" + Lines(1, 30);

        UnifiedDiff.Create(before, after, 20_000).Should().Be("content replaced (150 lines)");
    }

    [Fact]
    public void ASmallText_GetsAFullDiff_EvenWhenEveryLineChanged()
    {
        UnifiedDiff.Create("old note", "new note", 20_000).Should().Be("--- previous\n+++ current\n@@ -1 +1 @@\n-old note\n+new note\n");
    }

    [Fact]
    public void ADiffWithMoreEditsThanItsWorkAllows_IsASummary()
    {
        var before = Lines(1, 3000);
        var after = before.Replace("line 1500", "line 1500b");

        UnifiedDiff.Create(before, after, 20_000, maxWork: 0).Should().Be("content replaced (3000 lines)");
        UnifiedDiff.Create(before, after, 20_000).Should().Contain("+line 1500b");
    }

    [Fact]
    public void ReorderedLines_AreASummary_WithoutComputingTheDiff()
    {
        // Every line is still there, so the shared-lines check lets it through, but reversed: a full line diff of
        // this takes seconds of CPU, which used to go on in the background after the diff was summarized.
        var before = Lines(1, 20_000);
        var after = string.Join('\n', before.Split('\n').Reverse());

        var watch = Stopwatch.StartNew();
        UnifiedDiff.Create(before, after, 20_000).Should().Be("content replaced (20000 lines)");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("a\nb\nc", "a\nb\nc", 0, true)]
    [InlineData("a\nb\nc", "a\nx\nc", 1, false)]
    [InlineData("a\nb\nc", "a\nx\nc", 2, true)]
    [InlineData("a\nb\nc", "a\nc", 1, true)]
    [InlineData("a\nb\nc\nd", "d\nc\nb\na", 5, false)]
    [InlineData("a\nb\nc\nd", "d\nc\nb\na", 6, true)]
    [InlineData("", "x\ny", 2, false)]
    [InlineData("", "x\ny", 3, true)]
    public void EditsAtMost_CountsLineInsertionsAndDeletions(string before, string after, long maxEdits, bool expected)
    {
        UnifiedDiff.EditsAtMost(before.Split('\n'), after.Split('\n'), maxEdits).Should().Be(expected);
    }
}
