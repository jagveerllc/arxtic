using System.Text.Json;
using System.Text.Json.Nodes;

namespace Arxtic.Infrastructure.Connectors.Linear;

/// <summary>
/// A Linear source's settings (CONTRACTS C39.2), never secret:
/// <c>{"team": "ENG", "states": ["In Progress", "Todo"], "labels": ["customer"], "project": "Q4 launch", "assignee": "me", "maxItems": 50}</c>.
/// Every key is optional; each list holds at most <see cref="MaxEntries"/> entries of at most <see cref="MaxChars"/>
/// characters. Arxtic builds Linear's <c>IssueFilter</c> from them (<see cref="Filter"/>) for a query whose text is fixed
/// in code, so raw GraphQL, or any other key, is refused.
/// </summary>
public sealed record LinearSettings(
    string? Team, IReadOnlyList<string> States, IReadOnlyList<string> Labels, string? Project, bool AssignedToMe, int MaxItems)
{
    public const int MaxEntries = 20;
    public const int MaxChars = 100;
    public const int DefaultMaxItems = 50;
    public const int MaxItemsLimit = 100;

    private static readonly string[] Keys = ["team", "states", "labels", "project", "assignee", "maxItems"];

    /// <summary>
    /// The <c>IssueFilter</c> variable: <c>team: {key: {eqIgnoreCase}}</c>, <c>state: {name: {in}}</c>,
    /// <c>labels: {some: {name: {in}}}</c>, <c>project: {name: {eqIgnoreCase}}</c>, <c>assignee: {isMe: {eq: true}}</c>;
    /// the keys left out filter nothing.
    /// </summary>
    public JsonObject Filter()
    {
        var filter = new JsonObject();
        if (Team is not null)
            filter["team"] = new JsonObject { ["key"] = new JsonObject { ["eqIgnoreCase"] = Team } };
        if (States.Count > 0)
            filter["state"] = new JsonObject { ["name"] = new JsonObject { ["in"] = Array(States) } };
        if (Labels.Count > 0)
            filter["labels"] = new JsonObject { ["some"] = new JsonObject { ["name"] = new JsonObject { ["in"] = Array(Labels) } } };
        if (Project is not null)
            filter["project"] = new JsonObject { ["name"] = new JsonObject { ["eqIgnoreCase"] = Project } };
        if (AssignedToMe)
            filter["assignee"] = new JsonObject { ["isMe"] = new JsonObject { ["eq"] = true } };
        return filter;
    }

    private static JsonArray Array(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)JsonValue.Create(v))]);

    /// <summary>The settings in <paramref name="connectionConfig"/> (empty means every issue the account can read), or why they can't be used.</summary>
    public static (LinearSettings? Settings, string? Error) Parse(string? connectionConfig)
    {
        const string shape = "A Linear source's settings are a JSON object, such as {\"team\": \"ENG\", \"states\": [\"In Progress\"]}.";
        if (string.IsNullOrWhiteSpace(connectionConfig))
            return (new LinearSettings(null, [], [], null, false, DefaultMaxItems), null);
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
                    return (null, $"Unknown Linear setting '{Clip(property.Name)}'. A Linear source takes team, states, labels, project, assignee and maxItems; raw GraphQL isn't accepted.");

            var (team, teamError) = Text(root, "team");
            if (teamError is not null)
                return (null, teamError);
            var (project, projectError) = Text(root, "project");
            if (projectError is not null)
                return (null, projectError);
            var (states, statesError) = List(root, "states");
            if (statesError is not null)
                return (null, statesError);
            var (labels, labelsError) = List(root, "labels");
            if (labelsError is not null)
                return (null, labelsError);

            var assignedToMe = false;
            switch (Property(root, "assignee"))
            {
                case null or { ValueKind: JsonValueKind.Null }:
                    break;
                case { ValueKind: JsonValueKind.String } a when a.GetString()!.Trim().Length == 0:
                    break;
                case { ValueKind: JsonValueKind.String } a when a.GetString()!.Trim().Equals("me", StringComparison.OrdinalIgnoreCase):
                    assignedToMe = true;
                    break;
                default:
                    return (null, "assignee is \"me\" (issues assigned to the account's owner), or left out.");
            }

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
            return (new LinearSettings(team, states!, labels!, project, assignedToMe, maxItems), null);
        }
    }

    private static (string? Value, string? Error) Text(JsonElement root, string key)
    {
        switch (Property(root, key))
        {
            case null or { ValueKind: JsonValueKind.Null }:
                return (null, null);
            case { ValueKind: JsonValueKind.String } value:
                var text = value.GetString()!.Trim();
                if (text.Length == 0)
                    return (null, null);
                return Valid(text) ? (text, null) : (null, $"{key} is at most {MaxChars} characters on one line.");
            default:
                return (null, $"{key} is a name of at most {MaxChars} characters.");
        }
    }

    private static (IReadOnlyList<string>? Values, string? Error) List(JsonElement root, string key)
    {
        switch (Property(root, key))
        {
            case null or { ValueKind: JsonValueKind.Null }:
                return ([], null);
            case { ValueKind: JsonValueKind.Array } array:
                if (array.GetArrayLength() > MaxEntries)
                    return (null, $"{key} holds at most {MaxEntries} names.");
                var values = new List<string>();
                foreach (var entry in array.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String || entry.GetString()!.Trim() is not { Length: > 0 } text || !Valid(text))
                        return (null, $"Each of {key} is a name of 1 to {MaxChars} characters on one line.");
                    values.Add(text);
                }
                return (values.Distinct(StringComparer.Ordinal).ToList(), null);
            default:
                return (null, $"{key} is a list of names.");
        }
    }

    private static bool Valid(string text) => text.Length <= MaxChars && !text.Any(char.IsControl);

    private static JsonElement? Property(JsonElement root, string key)
    {
        foreach (var property in root.EnumerateObject())
            if (property.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    private static string Clip(string text) => text.Length <= 40 ? text : text[..40] + "…";
}
