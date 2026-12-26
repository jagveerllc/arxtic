using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Connectors;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Connectors;

public sealed class TableTextTests
{
    [Fact]
    public void Csv_BecomesATable_WithQuotedFieldsWhole()
    {
        const string csv = "Metric,October,November\r\nRevenue,\"$84,200\",\"$91,300\"\r\n\"Churn, \"\"logo\"\"\",9,5\r\n\r\nNote,\"two\nlines\",a|b\r\n";

        TableText.FromCsv(csv).Should().Be("""
            | Metric | October | November |
            | --- | --- | --- |
            | Revenue | $84,200 | $91,300 |
            | Churn, "logo" | 9 | 5 |
            | Note | two lines | a\|b |
            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void ARowOfFigures_IsNotOneNumber()
    {
        Figures.Numbers("Customers,396,412,437").Select(n => n.Bare).Should().Equal("396412437");

        Figures.Numbers(TableText.FromCsv("Customers,396,412,437")).Select(n => n.Bare).Should().Equal("396", "412", "437");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n,,\r\n")]
    public void NothingInIt_IsNoText(string csv) => TableText.FromCsv(csv).Should().BeEmpty();

    [Fact]
    public void OneWideRow_DoesNotWidenTheOthers()
    {
        var csv = new string(',', 20_000) + "x\n" + string.Concat(Enumerable.Repeat("1\n", 20_000));

        TableText.FromCsv(csv).Length.Should().BeLessThan(10 * csv.Length);
    }

    [Fact]
    public void Csv_BoundsRowsColumnsAndEscapedOutput()
    {
        var rows = string.Concat(Enumerable.Repeat("x\n", TableText.MaxCsvRows));
        TableText.FromCsv(rows).Should().NotContain(TableText.Cut);
        TableText.FromCsv(rows + "extra").Should().EndWith(TableText.Cut).And.NotContain("extra");
        var wide = string.Concat(Enumerable.Repeat("x,", TableText.MaxCsvColumns));
        TableText.FromCsv(wide + "\"extra\nrow\"\nkept").Should().Contain("kept").And.NotContain("extra").And.EndWith(TableText.Cut);
        var escaped = TableText.FromCsv(new string('|', TableText.MaxCsvCharacters));
        escaped.Length.Should().BeLessThanOrEqualTo(TableText.MaxCsvCharacters);
        escaped.Should().EndWith(TableText.Cut);
    }
}
