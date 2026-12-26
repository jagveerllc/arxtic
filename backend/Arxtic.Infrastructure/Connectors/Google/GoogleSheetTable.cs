using System.Globalization;
using System.Text.Json;
using Arxtic.Application.Connectors;

namespace Arxtic.Infrastructure.Connectors.Google;

/// <summary>
/// A Sheets values answer (<c>spreadsheets.values.get</c>, <c>majorDimension=ROWS</c>) as a table
/// (<see cref="TableText"/>), at most <c>maxRows</c> rows and <c>maxColumns</c> columns. Rows and columns beyond the
/// caps are cut, and a marker line says so.
/// </summary>
public static class GoogleSheetTable
{
    public static string Marker(int rows, int columns, bool moreRows, bool moreColumns) => (moreRows, moreColumns) switch
    {
        (true, true) => string.Create(CultureInfo.InvariantCulture, $"[... cut at {rows:N0} rows and {columns:N0} columns: the sheet has more ...]"),
        (true, false) => string.Create(CultureInfo.InvariantCulture, $"[... cut at {rows:N0} rows: the sheet has more ...]"),
        (false, true) => string.Create(CultureInfo.InvariantCulture, $"[... cut at {columns:N0} columns: the sheet has more ...]"),
        _ => string.Empty
    };

    public static string Write(JsonElement values, int maxRows, int maxColumns)
    {
        var rows = values.ValueKind == JsonValueKind.Object && values.TryGetProperty("values", out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(row => row.ValueKind == JsonValueKind.Array ? row.EnumerateArray().ToList() : []).ToList()
            : [];
        var kept = rows.Take(maxRows).ToList();
        var table = TableText.Write(kept.Select(row => row.Take(maxColumns).Select(Cell).ToList()));
        var marker = Marker(maxRows, maxColumns, rows.Count > maxRows, kept.Any(row => row.Count > maxColumns));
        return marker.Length > 0 ? $"{table}\n\n{marker}" : table;
    }

    /// <summary>One cell's text: formatted values are strings; numbers and booleans are written as JSON has them.</summary>
    public static string Cell(JsonElement cell) => cell.ValueKind switch
    {
        JsonValueKind.String => cell.GetString() ?? string.Empty,
        JsonValueKind.True => "TRUE",
        JsonValueKind.False => "FALSE",
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        _ => cell.GetRawText()
    };

    /// <summary>A sheet's name as A1 notation quotes it: in single quotes, with single quotes doubled.</summary>
    public static string QuoteSheet(string name) => $"'{name.Replace("'", "''", StringComparison.Ordinal)}'";
}
