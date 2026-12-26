using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;

namespace Arxtic.Application.LiveSections.Templates;

/// <summary>
/// A document template (CONTRACTS C14): a built-in one, from <c>templates/&lt;key&gt;.json</c> at the repository root (a
/// document's Markdown with <c>&lt;!-- live:&lt;ref&gt; --&gt;</c> markers, and the live sections those markers
/// become), or a workspace's own (C14.1: <see cref="Content"/> is ProseMirror JSON whose <c>liveSection</c> nodes name
/// the sections' refs, which are section IDs, and <see cref="Markdown"/> is empty). A sample of a built-in one
/// (<c>templates/samples/&lt;key&gt;.json</c>, key <c>sample:&lt;key&gt;</c>) is a template too: a document with real text,
/// whose sources are notes it brings along.
/// </summary>
public sealed record DocumentTemplate(
    string Key, string Name, string Description, string? Brief, string Markdown, IReadOnlyList<TemplateSection> Sections,
    string? Content = null)
{
    /// <summary>The source slots a request fills, each once, in the order the sections name them.</summary>
    public IReadOnlyList<TemplateInput> Slots =>
        Sections.SelectMany(s => s.Inputs).Where(i => i.Slot is not null).DistinctBy(i => i.Slot).ToList();

    /// <summary>The template without <paramref name="slots"/>, and without the sections that read nothing else.</summary>
    public DocumentTemplate Without(IReadOnlyCollection<string> slots)
    {
        var template = this;
        bool Gone(TemplateInput input) => input.Slot is { } slot
            ? slots.Contains(slot)
            : template.Sections.All(s => s.Ref != input.Section);
        while (template.Sections.Any(s => s.Inputs.Any(Gone)))
        {
            var sections = template.Sections.Select(s => s with { Inputs = s.Inputs.Where(i => !Gone(i)).ToList() }).Where(s => s.Inputs.Count > 0).ToList();
            template = template with { Sections = sections };
        }
        return template with
        {
            Markdown = TemplateCatalog.LiveBlock().Replace(Markdown, m => template.Sections.Any(s => s.Ref == m.Groups[1].Value) ? m.Value : string.Empty)
        };
    }
}

public sealed record TemplateSection(
    string Ref, string Title, string? Instruction, LiveSectionMode Mode, ChangesMode Changes, TemplateRhythm Rhythm,
    AddPosition? AddPosition, IReadOnlyList<TemplateInput> Inputs);

public sealed record TemplateRhythm(RhythmKind Kind, string? Time, DayOfWeek? Weekday);

/// <summary>
/// One input of a template section: a source slot the request fills (<see cref="Slot"/>, with what to call the source,
/// its connector, the config <see cref="Fields"/> a form asks for, <see cref="Config"/> defaults, an interval and a
/// <see cref="Hint"/> for the form), or another section of the template (<see cref="Section"/>, its ref). A slot with
/// <see cref="SameAs"/> usually takes the same field values as that earlier slot (the same repository for its releases
/// as for its commits): a form fills them in from it unless the person says otherwise. A workspace template's slot
/// names the source it was made from (<see cref="SourceId"/>), which a form offers first when the project has it. An
/// <see cref="Optional"/> slot can be left empty (<see cref="DocumentTemplate.Without"/>).
/// </summary>
public sealed record TemplateInput(
    string? Slot, string? Label, string? Name, ConnectorType? Connector, IReadOnlyList<string>? Fields, JsonElement? Config,
    CheckInterval? CheckInterval, string? Section, string? Hint = null, string? SameAs = null, Guid? SourceId = null,
    bool Optional = false);

/// <summary>
/// The built-in templates, embedded in the application from <c>templates/*.json</c> and checked when first loaded: the
/// key matches the file, every marker has its section and every section its marker, section inputs name other
/// sections of the template, a slot keeps one connector, and a slot's <c>sameAs</c> names an earlier slot with the same
/// connector that has its fields.
/// </summary>
public sealed partial class TemplateCatalog
{
    /// <summary>What a sample's key starts with, before the key of its template.</summary>
    public const string SamplePrefix = "sample:";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Lazy<IReadOnlyList<DocumentTemplate>> _templates = new(() => Load("templates.", string.Empty));
    private readonly Lazy<IReadOnlyList<DocumentTemplate>> _samples = new(() => Load("samples.", SamplePrefix));

    public IReadOnlyList<DocumentTemplate> All => _templates.Value;

    public IReadOnlyList<DocumentTemplate> Samples => _samples.Value;

    /// <summary>A template or a sample.</summary>
    public DocumentTemplate? Find(string key) => All.Concat(Samples).FirstOrDefault(t => t.Key == key);

    [GeneratedRegex(@"<!-- live:([A-Za-z0-9_-]+) -->")]
    internal static partial Regex Marker();

    [GeneratedRegex(@"<!-- live:([A-Za-z0-9_-]+) -->.*?<!-- /live -->\n*", RegexOptions.Singleline)]
    internal static partial Regex LiveBlock();

    private static string SlotShape(TemplateInput input) => JsonSerializer.Serialize(
        new { input.Label, input.Name, Fields = input.Fields ?? [], input.Config, input.CheckInterval, input.Hint, input.SameAs, input.Optional }, Json);

    private static IReadOnlyList<DocumentTemplate> Load(string resources, string keyPrefix)
    {
        var assembly = typeof(TemplateCatalog).Assembly;
        var templates = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(resources, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(n => Parse(keyPrefix + n[resources.Length..^".json".Length], Read(assembly, n)))
            .ToList();
        return templates;
    }

    private static string Read(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <exception cref="InvalidOperationException">The template breaks one of the rules above.</exception>
    internal static DocumentTemplate Parse(string fileKey, string json)
    {
        var template = JsonSerializer.Deserialize<DocumentTemplate>(json, Json)
                       ?? throw new InvalidOperationException($"Template {fileKey} is empty.");
        void Require(bool ok, string problem)
        {
            if (!ok)
                throw new InvalidOperationException($"Template {fileKey}: {problem}");
        }

        Require(template.Key == fileKey, $"its key '{template.Key}' isn't its file name");
        Require(!string.IsNullOrWhiteSpace(template.Name) && !string.IsNullOrWhiteSpace(template.Markdown), "a name and Markdown are required");
        var refs = template.Sections.Select(s => s.Ref).ToList();
        Require(refs.Distinct(StringComparer.Ordinal).Count() == refs.Count, "section refs repeat");
        var markers = Marker().Matches(template.Markdown).Select(m => m.Groups[1].Value).ToList();
        Require(markers.Order(StringComparer.Ordinal).SequenceEqual(refs.Order(StringComparer.Ordinal)), "its markers and sections don't match one to one");
        foreach (var section in template.Sections)
        {
            Require(!string.IsNullOrWhiteSpace(section.Title) && section.Inputs.Count > 0, $"section {section.Ref} needs a title and inputs");
            _ = new SectionRhythm(section.Rhythm.Kind, section.Rhythm.Time is { } t ? TimeOnly.Parse(t) : null, section.Rhythm.Weekday);
            foreach (var input in section.Inputs)
            {
                if (input.Section is { } other)
                    Require(other != section.Ref && refs.Contains(other), $"section {section.Ref} reads an unknown section '{other}'");
                else
                    Require(!string.IsNullOrWhiteSpace(input.Slot) && input.Connector is not null && !string.IsNullOrWhiteSpace(input.Label),
                        $"section {section.Ref} has an input without a slot, label or connector");
            }
        }
        var slots = template.Sections.SelectMany(s => s.Inputs).Where(i => i.Slot is not null).GroupBy(i => i.Slot).ToList();
        Require(slots.All(g => g.Select(i => i.Connector).Distinct().Count() == 1), "a slot is used with two connectors");
        // A slot read by several sections is one source: each mention describes it the same way.
        Require(slots.All(g => g.Select(SlotShape).Distinct(StringComparer.Ordinal).Count() == 1), "a slot is described two ways");
        var ordered = template.Slots;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].SameAs is not { } same)
                continue;
            var earlier = ordered.Take(i).FirstOrDefault(s => s.Slot == same);
            Require(earlier is not null && earlier.SameAs is null, $"slot {ordered[i].Slot} is the same as '{same}', which isn't an earlier slot of its own");
            Require(earlier!.Connector == ordered[i].Connector && (ordered[i].Fields ?? []).All((earlier.Fields ?? []).Contains),
                $"slot {ordered[i].Slot} is the same as '{same}', which has another connector or lacks one of its fields");
        }
        return template;
    }
}
