using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arxtic.Domain.Documents;

/// <summary>
/// A document's projection (CONTRACTS C5), version 1: its outline, live sections and blocks as the collab service
/// describes the accepted view. Blocks are the direct children of the document plus the direct children of each live
/// section (with its <see cref="ProjectionBlock.SectionId"/>); a live section node itself appears only in
/// <see cref="Sections"/>. Text, Markdown and hashes leave out pending insertions and keep pending deletions.
/// </summary>
public sealed record Projection(
    int V,
    string StateHash,
    IReadOnlyList<ProjectionOutlineItem> Outline,
    IReadOnlyList<ProjectionSection> Sections,
    IReadOnlyList<ProjectionBlock> Blocks,
    IReadOnlyList<ProjectionSuggestion> Suggestions,
    IReadOnlyList<Guid> DuplicateSectionIds,
    int WordCount)
{
    /// <summary>The only version this code reads.</summary>
    public const int SupportedVersion = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict
    };

    /// <summary>The section with this id, or null.</summary>
    public ProjectionSection? Section(Guid sectionId) => Sections.FirstOrDefault(s => s.SectionId == sectionId);

    /// <summary>The blocks of a live section, in document order.</summary>
    public IReadOnlyList<ProjectionBlock> BlocksOf(Guid sectionId) => Blocks.Where(b => b.SectionId == sectionId).ToList();

    /// <exception cref="FormatException">Not valid projection JSON, or another version.</exception>
    public static Projection Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return FromJson(document.RootElement);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Invalid projection JSON: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Reads a projection. Entries with an ID that isn't a UUID (a section's <c>sectionId</c>, a suggestion's
    /// <c>id</c>, a block's <c>sectionId</c> or <c>pendingSuggestionIds</c>, <c>duplicateSectionIds</c>) are left
    /// out and listed in <see cref="Skipped"/>, so one bad ID from an older or foreign writer can't make the whole
    /// document unreadable (CONTRACTS C2: IDs must be UUIDs). A block whose <c>sectionId</c> is bad reads as outside
    /// any section.
    /// </summary>
    /// <exception cref="FormatException">Not a projection object, another version, or not projection-shaped.</exception>
    public static Projection FromJson(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new FormatException("A projection must be a JSON object.");

        Wire? wire;
        try
        {
            wire = element.Deserialize<Wire>(Json);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Invalid projection JSON: {ex.Message}", ex);
        }

        if (wire is null || wire.V != SupportedVersion)
            throw new FormatException($"Unsupported projection version {wire?.V}; expected {SupportedVersion}.");

        var skipped = new List<string>();

        var sections = new List<ProjectionSection>();
        foreach (var (section, i) in (wire.Sections ?? []).Select((s, i) => (s, i)))
        {
            if (Id(section.SectionId) is { } sectionId)
                sections.Add(new ProjectionSection(sectionId, section.Block ?? string.Empty, section.Blocks ?? []) { Value = section.Value });
            else
                skipped.Add($"sections[{i}].sectionId {Show(section.SectionId)}");
        }

        var blocks = new List<ProjectionBlock>();
        foreach (var (block, i) in (wire.Blocks ?? []).Select((b, i) => (b, i)))
        {
            Guid? sectionId = null;
            if (block.SectionId is { ValueKind: not JsonValueKind.Null } rawSection)
            {
                sectionId = Id(rawSection);
                if (sectionId is null)
                    skipped.Add($"blocks[{i}].sectionId {Show(rawSection)}");
            }
            Guid? embedSectionId = null;
            if (block.EmbedSectionId is { ValueKind: not JsonValueKind.Null } rawEmbed)
            {
                embedSectionId = Id(rawEmbed);
                if (embedSectionId is null)
                    skipped.Add($"blocks[{i}].embedSectionId {Show(rawEmbed)}");
            }
            blocks.Add(new ProjectionBlock(
                block.Id ?? string.Empty,
                block.Type ?? string.Empty,
                sectionId,
                block.Text ?? string.Empty,
                block.Markdown ?? string.Empty,
                block.Hash ?? string.Empty,
                Ids(block.PendingSuggestionIds, $"blocks[{i}].pendingSuggestionIds", skipped))
            {
                EmbedSectionId = embedSectionId
            });
        }

        var suggestions = new List<ProjectionSuggestion>();
        foreach (var (suggestion, i) in (wire.Suggestions ?? []).Select((s, i) => (s, i)))
        {
            if (Id(suggestion.Id) is { } suggestionId)
                suggestions.Add(new ProjectionSuggestion(suggestionId, suggestion.Blocks ?? []));
            else
                skipped.Add($"suggestions[{i}].id {Show(suggestion.Id)}");
        }

        var threads = new List<ProjectionThread>();
        foreach (var (thread, i) in (wire.Threads ?? []).Select((t, i) => (t, i)))
        {
            if (Id(thread.ThreadId) is { } threadId)
                threads.Add(new ProjectionThread(threadId, thread.Blocks ?? [], thread.Quote ?? string.Empty));
            else
                skipped.Add($"threads[{i}].threadId {Show(thread.ThreadId)}");
        }

        var mentions = new List<ProjectionMention>();
        foreach (var (mention, i) in (wire.Mentions ?? []).Select((m, i) => (m, i)))
        {
            if (Id(mention.Id) is { } userId)
                mentions.Add(new ProjectionMention(userId, mention.Block ?? string.Empty));
            else
                skipped.Add($"mentions[{i}].id {Show(mention.Id)}");
        }

        var files = new List<Guid>();
        foreach (var (file, i) in (wire.Files ?? []).Select((f, i) => (f, i)))
        {
            // A file ID, or an object carrying one ({id} or {fileId}), whichever the writer chose.
            var value = file.ValueKind == JsonValueKind.Object
                ? file.TryGetProperty("fileId", out var fileId) ? fileId : file.TryGetProperty("id", out var id) ? id : default(JsonElement?)
                : file;
            if (Id(value) is { } fileGuid)
            {
                if (!files.Contains(fileGuid))
                    files.Add(fileGuid);
            }
            else
                skipped.Add($"files[{i}] {Show(file)}");
        }

        var embeds = new List<ProjectionEmbed>();
        foreach (var (embed, i) in (wire.Embeds ?? []).Select((e, i) => (e, i)))
        {
            if (Id(embed.SectionId) is { } embedded)
                embeds.Add(new ProjectionEmbed(embed.Block ?? string.Empty, embedded));
            else
                skipped.Add($"embeds[{i}].sectionId {Show(embed.SectionId)}");
        }

        var values = new List<ProjectionValue>();
        foreach (var (value, i) in (wire.Values ?? []).Select((v, i) => (v, i)))
        {
            if (Id(value.SectionId) is { } shown)
                values.Add(new ProjectionValue(value.Block ?? string.Empty, shown, value.Text ?? string.Empty));
            else
                skipped.Add($"values[{i}].sectionId {Show(value.SectionId)}");
        }

        return new Projection(
            wire.V,
            wire.StateHash ?? string.Empty,
            (wire.Outline ?? []).Select(o => new ProjectionOutlineItem(o.Block ?? string.Empty, o.Level, o.Text ?? string.Empty)).ToList(),
            sections,
            blocks,
            suggestions,
            Ids(wire.DuplicateSectionIds, "duplicateSectionIds", skipped),
            wire.WordCount)
        {
            DuplicateBlockIds = wire.DuplicateBlockIds ?? [],
            Threads = threads,
            Mentions = mentions,
            Files = files,
            Embeds = embeds,
            Values = values,
            Skipped = skipped
        };
    }

    /// <summary>
    /// The comment threads anchored in the full document (CONTRACTS C19.2, C5 additive): absent from older
    /// projections, which read as none.
    /// </summary>
    public IReadOnlyList<ProjectionThread> Threads { get; init; } = [];

    /// <summary>The people the document's text mentions, by block (C19.6, C5 additive).</summary>
    public IReadOnlyList<ProjectionMention> Mentions { get; init; } = [];

    /// <summary>The files the document's content shows (image <c>fileId</c>s), each once (C22, C5 additive).</summary>
    public IReadOnlyList<Guid> Files { get; init; } = [];

    /// <summary>
    /// The live sections of other documents this one shows (CONTRACTS C42.1, C5 additive): each <c>sectionEmbed</c> node
    /// of the accepted view, in document order; one section may be embedded twice. Absent from older projections, which
    /// read as none.
    /// </summary>
    public IReadOnlyList<ProjectionEmbed> Embeds { get; init; } = [];

    /// <summary>The live values in the document's text outside its live sections, in order (CONTRACTS C42.8).</summary>
    public IReadOnlyList<ProjectionValue> Values { get; init; } = [];

    /// <summary>The block IDs clients duplicated, which the collab service repairs on its next change.</summary>
    public IReadOnlyList<string> DuplicateBlockIds { get; init; } = [];

    /// <summary>
    /// Entries <see cref="FromJson"/> left out because their ID isn't a UUID, as <c>path value</c>. Not part of the
    /// JSON; callers log them with the document's ID.
    /// </summary>
    public IReadOnlyList<string> Skipped { get; init; } = [];

    private static Guid? Id(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.String } text && Guid.TryParseExact(text.GetString(), "D", out var id) ? id : null;

    private static List<Guid> Ids(List<JsonElement>? values, string path, List<string> skipped)
    {
        var ids = new List<Guid>();
        foreach (var (value, i) in (values ?? []).Select((v, i) => (v, i)))
        {
            if (Id(value) is { } id)
                ids.Add(id);
            else
                skipped.Add($"{path}[{i}] {Show(value)}");
        }
        return ids;
    }

    /// <summary>A short rendering of a bad value for logs.</summary>
    private static string Show(JsonElement? value)
    {
        var raw = value?.GetRawText() ?? "missing";
        return raw.Length <= 60 ? raw : raw[..60] + "…";
    }

    // The JSON as the collab service writes it; missing lists read as empty. IDs are read as raw JSON so a bad one
    // can be skipped rather than fail the whole projection.
    private sealed record Wire(
        int V,
        string? StateHash,
        List<OutlineWire>? Outline,
        List<SectionWire>? Sections,
        List<BlockWire>? Blocks,
        List<SuggestionWire>? Suggestions,
        List<JsonElement>? DuplicateSectionIds,
        List<string>? DuplicateBlockIds,
        int WordCount,
        List<ThreadWire>? Threads = null,
        List<MentionWire>? Mentions = null,
        List<JsonElement>? Files = null,
        List<EmbedWire>? Embeds = null,
        List<ValueWire>? Values = null);

    private sealed record EmbedWire(string? Block, JsonElement? SectionId);

    private sealed record ValueWire(string? Block, JsonElement? SectionId, string? Text);

    private sealed record ThreadWire(JsonElement? ThreadId, List<string>? Blocks, string? Quote);

    private sealed record MentionWire(JsonElement? Id, string? Block);

    private sealed record OutlineWire(string? Block, int Level, string? Text);

    private sealed record SectionWire(JsonElement? SectionId, string? Block, List<string>? Blocks, string? Value = null);

    private sealed record BlockWire(
        string? Id, string? Type, JsonElement? SectionId, string? Text, string? Markdown, string? Hash, List<JsonElement>? PendingSuggestionIds,
        JsonElement? EmbedSectionId = null);

    private sealed record SuggestionWire(JsonElement? Id, List<string>? Blocks);
}

/// <summary>A heading in the outline: its block id, level (1–3) and text.</summary>
public sealed record ProjectionOutlineItem(string Block, int Level, string Text);

/// <summary>A live section: its id, the id of its <c>liveSection</c> node, and its child block ids in order.</summary>
public sealed record ProjectionSection(Guid SectionId, string Block, IReadOnlyList<string> Blocks)
{
    /// <summary>What it says, when that is one short text another document can show as a live value (C42.8); else null.</summary>
    public string? Value { get; init; }
}

/// <summary>A block of the accepted view. <see cref="SectionId"/> is set for the children of a live section.</summary>
public sealed record ProjectionBlock(
    string Id,
    string Type,
    Guid? SectionId,
    string Text,
    string Markdown,
    string Hash,
    IReadOnlyList<Guid> PendingSuggestionIds)
{
    /// <summary>The <c>sectionEmbed</c> block type (CONTRACTS C42.1): another document's live section shown here.</summary>
    public const string EmbedType = "sectionEmbed";

    /// <summary>The section a <c>sectionEmbed</c> block shows; null for every other block (C5 additive).</summary>
    public Guid? EmbedSectionId { get; init; }

    /// <summary>A <c>sectionEmbed</c>: it holds only a reference, never text.</summary>
    public bool IsEmbed => Type == EmbedType;
}

/// <summary>An embedded section (C42.1): the <c>sectionEmbed</c> block's ID and the section it shows.</summary>
public sealed record ProjectionEmbed(string Block, Guid SectionId);

/// <summary>A live value in the text (C42.8): the block it is in, the section that keeps it, and what it says now.</summary>
public sealed record ProjectionValue(string Block, Guid SectionId, string Text);

/// <summary>A pending suggestion and the blocks it touches.</summary>
public sealed record ProjectionSuggestion(Guid Id, IReadOnlyList<string> Blocks);

/// <summary>A comment thread's anchor: the blocks its marks are in, and the text it quotes.</summary>
public sealed record ProjectionThread(Guid ThreadId, IReadOnlyList<string> Blocks, string Quote);

/// <summary>A person mentioned in the document's text (<see cref="UserId"/>), and the block the mention is in.</summary>
public sealed record ProjectionMention(Guid UserId, string Block);
