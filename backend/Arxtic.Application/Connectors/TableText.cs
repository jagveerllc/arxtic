using System.Text;

namespace Arxtic.Application.Connectors;

/// <summary>
/// Tables as a source keeps them: a Markdown table, whether they came as CSV or from a spreadsheet. In CSV a row of
/// figures (<c>396,412,437</c>) reads as one number, to people, to the model and to the check of the numbers it writes.
/// </summary>
public static class TableText
{
    public const int MaxCsvRows = 2000;
    public const int MaxCsvColumns = 50;
    public const int MaxCsvCharacters = 500_000;
    public const string Cut = "[... CSV truncated ...]";

    /// <summary>Read one row at a time. Bound raw cell data as well as the Markdown it expands into.</summary>
    public static string FromCsv(string csv)
    {
        var table = new StringBuilder();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var start = true;
        var cut = false;
        var rows = 0;
        var remaining = MaxCsvCharacters;
        for (var i = 0; i <= csv.Length; i++)
        {
            var end = i == csv.Length;
            var c = end ? '\n' : csv[i];
            if (end || !quoted && c is ',' or '\n')
            {
                if (row.Count < MaxCsvColumns)
                    row.Add(field.ToString());
                else
                    cut = true;
                field.Clear();
                start = true;
                if (c != '\n')
                    continue;
                AppendRow(table, row);
                row.Clear();
                if (++rows >= MaxCsvRows || table.Length >= MaxCsvCharacters)
                {
                    cut |= i + 1 < csv.Length || table.Length > MaxCsvCharacters;
                    break;
                }
                continue;
            }

            if (c == '"' && quoted && i + 1 < csv.Length && csv[i + 1] == '"')
                i++;
            else if (c == '"' && (quoted || start))
            {
                quoted = !quoted;
                start = false;
                continue;
            }
            start = false;
            if (row.Count == MaxCsvColumns)
                continue;
            if (remaining-- == 0)
            {
                row.Add(field.ToString());
                AppendRow(table, row);
                cut = true;
                break;
            }
            field.Append(c);
        }
        if (!cut)
            return table.ToString();
        const string marker = "\n\n" + Cut;
        if (table.Length > MaxCsvCharacters - marker.Length)
            table.Length = MaxCsvCharacters - marker.Length;
        if (table.Length > 0 && char.IsHighSurrogate(table[^1]))
            table.Length--;
        return table.Length == 0 ? Cut : table.Append(marker).ToString();
    }

    /// <summary>Keep each row's own width. Padding each to the widest could turn a small file into a huge one.</summary>
    public static string Write(IEnumerable<IReadOnlyList<string>> rows)
    {
        var table = new StringBuilder();
        foreach (var row in rows)
            AppendRow(table, row);
        return table.ToString();
    }

    private static void AppendRow(StringBuilder table, IReadOnlyList<string> row)
    {
        if (!row.Any(cell => !string.IsNullOrWhiteSpace(cell)))
            return;
        var first = table.Length == 0;
        if (!first)
            table.Append('\n');
        table.Append("| ").AppendJoin(" | ", row.Select(Cell)).Append(" |");
        if (first)
            table.Append("\n| ").AppendJoin(" | ", row.Select(_ => "---")).Append(" |");
    }

    private static string Cell(string text) =>
        text.Trim().ReplaceLineEndings(" ").Replace("|", "\\|", StringComparison.Ordinal);
}
