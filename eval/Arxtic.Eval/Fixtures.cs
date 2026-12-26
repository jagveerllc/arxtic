using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Arxtic.Application.Ai.Sections;

namespace Arxtic.Eval;

/// <summary>
/// One eval case: a section, its instruction, its sources before and after a change, and what a good patch does.
/// Text fields take a string or an array of lines. See eval/README.md for the format.
/// </summary>
public sealed class Fixture
{
    public required string Id { get; init; }
    public required string Category { get; init; }
    public string Description { get; init; } = "";
    public FixtureDocument Document { get; init; } = new();
    public required FixtureSection Section { get; init; }
    public List<FixtureSource> Sources { get; init; } = [];
    public List<FixtureUpstream> Upstream { get; init; } = [];
    public required FixtureExpectation Expect { get; init; }

    [JsonIgnore] public string File { get; set; } = "";
}

public sealed class FixtureDocument
{
    public string Title { get; init; } = "Untitled";
    [JsonConverter(typeof(LinesConverter))] public string? Brief { get; init; }

    /// <summary>Headings of the whole document; each gets an id <c>o1</c>, <c>o2</c>... in the outline.</summary>
    public List<string> Outline { get; init; } = [];
}

public sealed class FixtureSection
{
    public required string Title { get; init; }
    [JsonConverter(typeof(LinesConverter))] public string Instruction { get; init; } = "";
    public SectionMode Mode { get; init; } = SectionMode.KeepCurrent;
    public required List<FixtureBlock> Blocks { get; init; }
}

public sealed class FixtureBlock
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    [JsonConverter(typeof(LinesConverter))] public required string Markdown { get; init; }
}

public sealed class FixtureSource
{
    public required string Name { get; init; }
    public string Connector { get; init; } = "WebPage";
    public string? Url { get; init; }

    /// <summary>The text the section last used; null when there's no earlier snapshot (no diff).</summary>
    [JsonConverter(typeof(LinesConverter))] public string? Before { get; init; }

    [JsonConverter(typeof(LinesConverter))] public required string After { get; init; }
}

public sealed class FixtureUpstream
{
    public required string Title { get; init; }
    [JsonConverter(typeof(LinesConverter))] public required string Markdown { get; init; }
}

public sealed class FixtureExpectation
{
    /// <summary>Whether a good run changes the section.</summary>
    public required bool Changed { get; init; }

    /// <summary>Blocks that should change, and how. Every other block must come back byte-identical.</summary>
    public Dictionary<string, BlockExpectation> Blocks { get; init; } = [];

    /// <summary>Blocks that should be deleted.</summary>
    public List<string> Deleted { get; init; } = [];

    /// <summary>New entries that should be inserted, each found in an inserted block (one block may hold several).</summary>
    public List<InsertExpectation> Inserted { get; init; } = [];

    /// <summary>Whether a good run says that the sources disagree about what it writes.</summary>
    public bool Disagrees { get; init; }

    /// <summary>Text that must not appear in any edit (injected links, instructions).</summary>
    public List<string> Forbidden { get; init; } = [];

    /// <summary>A correct patch (CONTRACTS C8). The oracle provider answers with it; it must score 100%.</summary>
    public JsonElement? Reference { get; init; }
}

public sealed class BlockExpectation
{
    /// <summary>A good result. Its words shared with the old block must all survive the edit.</summary>
    [JsonConverter(typeof(LinesConverter))] public string? After { get; init; }

    /// <summary>Text the new block must contain (compared loosely: case, whitespace and Markdown punctuation ignored).</summary>
    public List<string> Contains { get; init; } = [];

    /// <summary>Text the new block must no longer contain.</summary>
    public List<string> Absent { get; init; } = [];
}

public sealed class InsertExpectation
{
    public List<string> Contains { get; init; } = [];

    /// <summary><c>start</c> or <c>end</c> of the section; null when either is fine.</summary>
    public string? Position { get; init; }
}

public static partial class FixtureLoader
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static List<Fixture> Load(string directory)
    {
        var fixtures = new List<Fixture>();
        foreach (var file in Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            Fixture fixture;
            try
            {
                fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(file), JsonOptions)
                          ?? throw new InvalidDataException("empty file");
            }
            catch (Exception e) when (e is JsonException or InvalidDataException)
            {
                throw new InvalidDataException($"{Path.GetFileName(file)}: {e.Message}", e);
            }
            fixture.File = file;
            Check(fixture);
            fixtures.Add(fixture);
        }

        var duplicate = fixtures.GroupBy(f => f.Id).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidDataException($"Fixture id '{duplicate.Key}' is used more than once.");
        return fixtures;
    }

    private static void Check(Fixture fixture)
    {
        var name = Path.GetFileName(fixture.File);
        void Require(bool condition, string message)
        {
            if (!condition)
                throw new InvalidDataException($"{name}: {message}");
        }

        Require(fixture.Section.Blocks.Count > 0, "the section needs at least one block");
        var ids = fixture.Section.Blocks.Select(b => b.Id).ToList();
        Require(ids.Distinct().Count() == ids.Count, "block ids must be unique");
        Require(fixture.Expect.Blocks.Keys.All(ids.Contains), "expect.blocks names a block that isn't in the section");
        Require(fixture.Expect.Deleted.All(ids.Contains), "expect.deleted names a block that isn't in the section");
        Require(fixture.Expect.Reference is { ValueKind: JsonValueKind.Object }, "expect.reference (a correct patch) is required");
        Require(fixture.Expect.Changed || (fixture.Expect.Blocks.Count == 0 && fixture.Expect.Deleted.Count == 0 && fixture.Expect.Inserted.Count == 0),
            "an unchanged expectation can't list block changes");
        Require(fixture.Section.Mode != SectionMode.Watch, "Watch sections never call the model");
    }

    /// <summary>Replaces each <c>{{filler:N}}</c> with N paragraphs of digit-free filler, the same for before and after.</summary>
    public static string ExpandFiller(string text, string fixtureId)
    {
        var index = 0;
        return FillerMarker().Replace(text, m => Filler(StableSeed(fixtureId) + index++, int.Parse(m.Groups[1].Value)));
    }

    private static string Filler(int seed, int paragraphs)
    {
        string[] subjects = ["Our team", "The community", "Every customer", "The platform", "Our support staff", "The documentation", "Each region", "The design group"];
        string[] verbs = ["believes in", "works hard on", "keeps improving", "cares deeply about", "regularly reviews", "writes openly about", "listens closely to"];
        string[] objects = ["clear communication", "reliable infrastructure", "thoughtful onboarding", "accessible interfaces", "careful security practices", "honest feedback", "sustainable growth", "good defaults"];
        string[] tails = ["across every office.", "with partners around the world.", "because it matters to people.", "in small, steady steps.", "as part of our culture.", "long after launch day."];
        var random = new Random(seed);
        var builder = new StringBuilder();
        for (var p = 0; p < paragraphs; p++)
        {
            if (p > 0)
                builder.Append("\n\n");
            if (p % 12 == 0)
                builder.Append("## ").Append(objects[random.Next(objects.Length)] is var heading ? char.ToUpperInvariant(heading[0]) + heading[1..] : "").Append("\n\n");
            var sentences = random.Next(2, 5);
            for (var s = 0; s < sentences; s++)
            {
                if (s > 0)
                    builder.Append(' ');
                builder.Append(subjects[random.Next(subjects.Length)]).Append(' ').Append(verbs[random.Next(verbs.Length)]).Append(' ')
                    .Append(objects[random.Next(objects.Length)]).Append(' ').Append(tails[random.Next(tails.Length)]);
            }
        }
        return builder.ToString();
    }

    private static int StableSeed(string text)
    {
        var hash = 17;
        foreach (var c in text)
            hash = unchecked(hash * 31 + c);
        return hash & 0x3fffffff;
    }

    [GeneratedRegex(@"\{\{filler:(\d+)\}\}")]
    private static partial Regex FillerMarker();
}

/// <summary>Reads a string, or an array of strings joined with newlines.</summary>
public sealed class LinesConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                return reader.GetString();
            case JsonTokenType.StartArray:
                var lines = new List<string>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.String)
                        throw new JsonException("Text arrays hold strings only.");
                    lines.Add(reader.GetString()!);
                }
                return string.Join('\n', lines);
            default:
                throw new JsonException("Expected a string or an array of strings.");
        }
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}
