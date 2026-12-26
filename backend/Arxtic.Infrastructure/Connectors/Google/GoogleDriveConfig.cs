using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arxtic.Application.Google;

namespace Arxtic.Infrastructure.Connectors.Google;

/// <summary>
/// A Google Drive source's settings (CONTRACTS C36.2), as the connector reads them:
/// <c>{"file": "&lt;the ID of a picked file&gt;", "name"?, "sheet"?, "range"?}</c>. The name is only for people.
/// </summary>
public sealed record GoogleDriveConfig(string FileId, string? Sheet, A1Range? Range)
{
    public const int MaxValueLength = 200;
    public const int MaxSheetNameLength = 100;

    public const string Usage = "Choose a file in Google Drive.";

    /// <summary>The settings, or an error for people (a 400 when a source is saved, a failed check when read).</summary>
    public static (GoogleDriveConfig? Config, string? Error) Parse(string? connectionConfig)
    {
        if (string.IsNullOrWhiteSpace(connectionConfig))
            return (null, Usage);
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(connectionConfig);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return (null, Usage);
        }
        if (root.ValueKind != JsonValueKind.Object)
            return (null, Usage);

        var file = Text(root, "file", out var fileError);
        Text(root, "name", out var nameError);
        var sheet = Text(root, "sheet", out var sheetError);
        var range = Text(root, "range", out var rangeError);
        if ((fileError ?? nameError ?? sheetError ?? rangeError) is { } typeError)
            return (null, typeError);
        if (file is null)
            return (null, Usage);
        if (!PickedFiles.IsId(file))
            return (null, "file must be the ID of a file chosen in Google Drive.");
        if (sheet is not null && (sheet.Length > MaxSheetNameLength || sheet.Any(char.IsControl)))
            return (null, $"sheet must be a sheet's name, at most {MaxSheetNameLength} characters.");
        A1Range? a1 = null;
        if (range is not null && (a1 = A1Range.Parse(range)) is null)
            return (null, "range must be an A1 range, such as A1:F200, A:F or 2:500.");
        return (new GoogleDriveConfig(file, sheet, a1), null);
    }

    private static string? Text(JsonElement root, string key, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String)
        {
            error = $"{key} must be text.";
            return null;
        }
        var text = value.GetString()!.Trim();
        if (text.Length > MaxValueLength)
        {
            error = $"{key} must be at most {MaxValueLength} characters.";
            return null;
        }
        return text.Length == 0 ? null : text;
    }
}

/// <summary>
/// An A1 range without a sheet name (<c>A1:F200</c>, <c>B3</c>, <c>A:F</c>, <c>2:500</c>, <c>A5:F</c>), as numbers:
/// columns and rows from 1, with a missing end meaning "to the end of the sheet".
/// </summary>
public sealed partial record A1Range(int StartColumn, int StartRow, int? EndColumn, int? EndRow)
{
    public const int MaxColumn = 18_278; // ZZZ
    public const int MaxRow = 10_000_000;

    [GeneratedRegex("^(?<c1>[A-Za-z]{1,3})?(?<r1>[1-9][0-9]{0,7})?(?::(?<c2>[A-Za-z]{1,3})?(?<r2>[1-9][0-9]{0,7})?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static A1Range? Parse(string text)
    {
        var match = Pattern().Match(text.Trim());
        if (!match.Success)
            return null;
        var (c1, r1, c2, r2) = (match.Groups["c1"], match.Groups["r1"], match.Groups["c2"], match.Groups["r2"]);
        var twoSided = text.Contains(':');
        if (!c1.Success && !r1.Success)
            return null;
        if (twoSided && !c2.Success && !r2.Success)
            return null;
        if (!twoSided)
        {
            // A single cell (B3) or a whole column (B); a bare row number isn't A1.
            if (!c1.Success)
                return null;
            var column = Column(c1.Value);
            return r1.Success ? Make(column, Row(r1.Value), column, Row(r1.Value)) : Make(column, 1, column, null);
        }
        // Both sides name a column (A1:F200, A:F, A5:F), or neither does and both name a row (2:500).
        if (c1.Success != c2.Success)
            return null;
        if (!c1.Success && !(r1.Success && r2.Success))
            return null;
        return Make(
            c1.Success ? Column(c1.Value) : 1,
            r1.Success ? Row(r1.Value) : 1,
            c2.Success ? Column(c2.Value) : null,
            r2.Success ? Row(r2.Value) : null);
    }

    private static A1Range? Make(int startColumn, int startRow, int? endColumn, int? endRow)
    {
        if (startColumn > MaxColumn || endColumn > MaxColumn || startRow > MaxRow || endRow > MaxRow)
            return null;
        if (endColumn < startColumn || endRow < startRow)
            return null;
        return new A1Range(startColumn, startRow, endColumn, endRow);
    }

    private static int Column(string letters)
    {
        var column = 0;
        foreach (var c in letters.ToUpperInvariant())
            column = column * 26 + (c - 'A' + 1);
        return column;
    }

    private static int Row(string digits) => int.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);

    /// <summary>The column's letters (1 is A, 27 is AA).</summary>
    public static string Letters(int column)
    {
        var letters = string.Empty;
        while (column > 0)
        {
            var rem = (column - 1) % 26;
            letters = (char)('A' + rem) + letters;
            column = (column - 1) / 26;
        }
        return letters;
    }

    /// <summary>
    /// The range to ask Sheets for: this one cut to <paramref name="rows"/> + 1 rows and <paramref name="columns"/> + 1
    /// columns from its start, so an answer with more than the caps shows that there was more.
    /// </summary>
    public string Bounded(int rows, int columns)
    {
        var lastColumn = Math.Min(EndColumn ?? int.MaxValue, Math.Min(MaxColumn, StartColumn + columns));
        var lastRow = Math.Min(EndRow ?? int.MaxValue, Math.Min(MaxRow, StartRow + rows));
        return $"{Letters(StartColumn)}{StartRow}:{Letters(lastColumn)}{lastRow}";
    }

    /// <summary>The whole sheet's range, as <see cref="Bounded"/> cuts it.</summary>
    public static A1Range Whole { get; } = new(1, 1, null, null);
}
