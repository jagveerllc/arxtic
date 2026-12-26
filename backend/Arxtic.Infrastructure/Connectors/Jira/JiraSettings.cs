using System.Text.Json;
using System.Text.RegularExpressions;

namespace Arxtic.Infrastructure.Connectors.Jira;

/// <summary>
/// A Jira source's settings (CONTRACTS C39.1), never secret:
/// <c>{"jql": "project = ENG AND status != Done ORDER BY updated DESC", "maxItems": 50, "fields": ["labels"]}</c>.
/// <list type="bullet">
/// <item><c>jql</c> (required): at most <see cref="MaxJqlChars"/> characters.</item>
/// <item><c>maxItems</c>: 1 to <see cref="MaxItemsLimit"/>, <see cref="DefaultMaxItems"/> by default.</item>
/// <item><c>fields</c>: at most <see cref="MaxFields"/> field IDs (<c>labels</c>, <c>customfield_10016</c>). Summary,
/// status, assignee, priority, updated, created and description are always read; any other field listed is shown with
/// each issue and as a column.</item>
/// </list>
/// Any other key is refused, so nothing but these three reaches Jira.
/// </summary>
public sealed partial record JiraSettings(string Jql, int MaxItems, IReadOnlyList<string> Fields)
{
    public const int MaxJqlChars = 2000;
    public const int DefaultMaxItems = 50;
    public const int MaxItemsLimit = 100;
    public const int MaxFields = 15;

    /// <summary>What every check reads, whatever <c>fields</c> lists.</summary>
    public static readonly IReadOnlyList<string> BaseFields = ["summary", "status", "assignee", "priority", "updated", "created", "description"];

    private static readonly string[] Keys = ["jql", "maxItems", "fields"];

    [GeneratedRegex("^[A-Za-z0-9_.]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldPattern();

    /// <summary>The fields beyond <see cref="BaseFields"/>, in the order given, each once.</summary>
    public IReadOnlyList<string> ExtraFields =>
        Fields.Where(f => !BaseFields.Contains(f, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>What the search asks for: <see cref="BaseFields"/>, then <see cref="ExtraFields"/>.</summary>
    public IReadOnlyList<string> RequestedFields => [.. BaseFields, .. ExtraFields];

    /// <summary>The settings in <paramref name="connectionConfig"/>, or why they can't be used.</summary>
    public static (JiraSettings? Settings, string? Error) Parse(string? connectionConfig)
    {
        const string shape = "A Jira source needs a JQL query: {\"jql\": \"project = ENG ORDER BY updated DESC\"}.";
        if (string.IsNullOrWhiteSpace(connectionConfig))
            return (null, shape);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(connectionConfig);
        }
        catch (JsonException)
        {
            return (null, shape);
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, shape);
            foreach (var property in root.EnumerateObject())
                if (!Keys.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                    return (null, $"Unknown Jira setting '{Clip(property.Name)}'. A Jira source takes jql, maxItems and fields.");

            var jql = Property(root, "jql") is { ValueKind: JsonValueKind.String } j ? j.GetString()!.Trim() : null;
            if (string.IsNullOrEmpty(jql))
                return (null, shape);
            if (jql.Length > MaxJqlChars)
                return (null, $"The JQL query is at most {MaxJqlChars} characters.");
            if (jql.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
                return (null, "The JQL query can't hold control characters.");

            var maxItems = DefaultMaxItems;
            switch (Property(root, "maxItems"))
            {
                case null or { ValueKind: JsonValueKind.Null }:
                    break;
                case { ValueKind: JsonValueKind.Number } n when n.TryGetInt32(out var value) && value is >= 1 and <= MaxItemsLimit:
                    maxItems = value;
                    break;
                default:
                    return (null, $"maxItems must be a whole number from 1 to {MaxItemsLimit}.");
            }

            var fields = new List<string>();
            switch (Property(root, "fields"))
            {
                case null or { ValueKind: JsonValueKind.Null }:
                    break;
                case { ValueKind: JsonValueKind.Array } array:
                    if (array.GetArrayLength() > MaxFields)
                        return (null, $"At most {MaxFields} fields.");
                    foreach (var field in array.EnumerateArray())
                    {
                        if (field.ValueKind != JsonValueKind.String || !FieldPattern().IsMatch(field.GetString()!))
                            return (null, "Each field is a Jira field ID of letters, digits, '_' and '.' (at most 64), such as labels or customfield_10016.");
                        fields.Add(field.GetString()!);
                    }
                    break;
                default:
                    return (null, "fields is a list of Jira field IDs.");
            }
            return (new JiraSettings(jql, maxItems, fields), null);
        }
    }

    private static JsonElement? Property(JsonElement root, string key)
    {
        foreach (var property in root.EnumerateObject())
            if (property.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    private static string Clip(string text) => text.Length <= 40 ? text : text[..40] + "…";
}
