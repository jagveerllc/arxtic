using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arxtic.Application.Ai.Sections;

/// <summary>A block patch operation. Serialized with its wire name (<c>replace</c>, <c>insert_after</c>...).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PatchOp>))]
public enum PatchOp
{
    [JsonStringEnumMemberName("replace")] Replace,
    [JsonStringEnumMemberName("insert_after")] InsertAfter,
    [JsonStringEnumMemberName("insert_before")] InsertBefore,
    [JsonStringEnumMemberName("delete")] Delete
}

public static class PatchOps
{
    public static string ToWireName(this PatchOp op) => op switch
    {
        PatchOp.Replace => "replace",
        PatchOp.InsertAfter => "insert_after",
        PatchOp.InsertBefore => "insert_before",
        PatchOp.Delete => "delete",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null)
    };

    public static bool TryParse(string? wireName, out PatchOp op)
    {
        switch (wireName)
        {
            case "replace": op = PatchOp.Replace; return true;
            case "insert_after": op = PatchOp.InsertAfter; return true;
            case "insert_before": op = PatchOp.InsertBefore; return true;
            case "delete": op = PatchOp.Delete; return true;
            default: op = default; return false;
        }
    }
}

/// <summary>A citation as the model wrote it: a source or upstream key and a quote.</summary>
public sealed record PatchCitation(string Source, string Quote)
{
    /// <summary>
    /// Agents and the assistant (C25.5): a web address cited with a quote nobody can check. It is shown unverified,
    /// isn't flagged for that, and supports no figure or link. Never set for a section run.
    /// </summary>
    public string? Url { get; init; }

    /// <summary>A cited web address (C25.5).</summary>
    public static PatchCitation OfUrl(string url, string quote) => new(url, quote) { Url = url };
}

/// <summary>One edit as the model wrote it. <see cref="Markdown"/> is null for <see cref="PatchOp.Delete"/>.</summary>
public sealed record PatchEdit(PatchOp Op, string Block, string? Markdown, IReadOnlyList<PatchCitation> Citations)
{
    /// <summary>A section run: what inputs listed later say instead about a fact this edit writes. The first listed counts.</summary>
    public IReadOnlyList<PatchCitation> Disagrees { get; init; } = [];
}

/// <summary>
/// The model's reply for a section run (CONTRACTS C8), parsed from JSON that follows <see cref="BlockPatchSchema"/>.
/// </summary>
public sealed record BlockPatch(bool Changed, string Summary, IReadOnlyList<PatchEdit> Edits)
{
    /// <summary>
    /// Reads a reply that passed the schema check (as <see cref="IAiClient.AskAsync"/> returns it).
    /// </summary>
    /// <exception cref="FormatException">The JSON doesn't have the patch shape.</exception>
    public static BlockPatch FromJson(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
            throw new FormatException("A block patch must be a JSON object.");

        var changed = json.TryGetProperty("changed", out var c) && c.ValueKind == JsonValueKind.True;
        var summary = String(json, "summary") ?? string.Empty;
        var edits = new List<PatchEdit>();
        if (json.TryGetProperty("edits", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new FormatException("Each edit must be a JSON object.");
                var opName = String(item, "op");
                if (!PatchOps.TryParse(opName, out var op))
                    throw new FormatException($"Unknown edit op '{opName}'.");
                edits.Add(new PatchEdit(op, String(item, "block") ?? string.Empty, String(item, "markdown"), Quotes(item, "citations"))
                {
                    Disagrees = Quotes(item, "disagrees")
                });
            }
        }

        return new BlockPatch(changed, summary, edits);
    }

    private static List<PatchCitation> Quotes(JsonElement edit, string property)
    {
        var citations = new List<PatchCitation>();
        if (!edit.TryGetProperty(property, out var items) || items.ValueKind != JsonValueKind.Array)
            return citations;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && String(item, "source") is { } source && String(item, "quote") is { } quote)
                citations.Add(new PatchCitation(source, quote));
        }
        return citations;
    }

    private static string? String(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>How an edit may be used (CONTRACTS C8).</summary>
public enum EditVerdict
{
    /// <summary>Suggested, or applied directly in automatic mode.</summary>
    Ok,

    /// <summary>Suggested with a warning; never applied directly.</summary>
    Flagged,

    /// <summary>Skipped.</summary>
    Dropped
}

/// <summary>The reasons a <see cref="ValidatedEdit"/> carries, as stored and shown (CONTRACTS C8).</summary>
public static class EditReason
{
    // Flagged
    public const string NoCitation = nameof(NoCitation);
    public const string CitationNotFound = nameof(CitationNotFound);
    public const string UnsupportedNumber = nameof(UnsupportedNumber);
    public const string HiddenCharacters = nameof(HiddenCharacters);
    public const string UnsupportedLink = nameof(UnsupportedLink);

    // Flagged, for a section run: an input listed later says something else than the one the edit follows.
    public const string SourcesDisagree = nameof(SourcesDisagree);

    // Dropped
    public const string UnknownBlock = nameof(UnknownBlock);
    public const string OutsideSection = nameof(OutsideSection);
    public const string EmptyMarkdown = nameof(EmptyMarkdown);
    public const string OpNotAllowed = nameof(OpNotAllowed);
    public const string TooManyEdits = nameof(TooManyEdits);
    public const string DuplicateBlock = nameof(DuplicateBlock);

    // Dropped, for a section run: people rejected this change, and the source still says the same (C11).
    public const string AlreadyRejected = nameof(AlreadyRejected);

    // Dropped, for agents and the assistant (C25.5): a block outside the patch's scope (in document scope, one inside a
    // live section), or a replace or delete of a live section's own node.
    public const string OutsideScope = nameof(OutsideScope);
    public const string SectionNode = nameof(SectionNode);

    // Apply automatically: the whole patch removes too much of the section, so each of its edits is suggested
    // (Flagged) instead of applied, whether the validator's estimate or the collab service's measure found it.
    public const string LargeDeletion = nameof(LargeDeletion);

    // Apply automatically: with what the section's earlier direct patches removed since a person last reviewed it, the
    // patch removes too much of it (C25.3), so each of its edits is suggested (Flagged) instead of applied.
    public const string CumulativeDeletion = nameof(CumulativeDeletion);

    /// <summary>
    /// The detail of an <see cref="UnsupportedNumber"/> whose figure is supported but not the symbol right before it
    /// (C25.4): <c>≳20</c> or <c>›20</c> where the support has <c>20</c>.
    /// </summary>
    public const string SymbolDetail = "symbol";
}

/// <summary>
/// A citation resolved against the run's inputs. <see cref="SourceId"/>, <see cref="SnapshotId"/>, <see cref="Url"/>
/// and <see cref="FetchedAt"/> are set for a source; <see cref="SectionId"/> for an upstream section; neither for an
/// unknown key.
/// </summary>
/// <param name="Key">The key the model used (<c>s1</c>, <c>u1</c>...).</param>
/// <param name="Quote">The quote as the model wrote it, cut to 500 characters.</param>
/// <param name="Verified">The quote was found in the cited input (CONTRACTS C2 normalization).</param>
/// <param name="InText">False for a quote only removed lines hold: the input no longer says it, which is the point.</param>
/// <param name="Disagrees">The input says something else than the edit (<see cref="PatchEdit.Disagrees"/>).</param>
public sealed record ResolvedCitation(
    string Key,
    string? Name,
    string Quote,
    Guid? SourceId,
    Guid? SnapshotId,
    Guid? SectionId,
    string? Url,
    DateTimeOffset? FetchedAt,
    bool Verified,
    bool InText = true,
    bool Disagrees = false);

/// <summary>An edit with its verdict, the reasons for it, and its resolved citations.</summary>
public sealed record ValidatedEdit(
    PatchEdit Edit,
    EditVerdict Verdict,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<ResolvedCitation> Citations)
{
    /// <summary>
    /// More about some reasons, by reason: <c>UnsupportedNumber</c> → <see cref="EditReason.SymbolDetail"/> when the
    /// figure is supported but the symbol before it isn't (C25.4). Not stored with the suggestion.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Details { get; init; }
}

/// <summary>
/// A validated patch. <see cref="Changed"/> is true only when the model reported a change and at least one edit
/// wasn't dropped. <see cref="LargeDeletion"/> means the edits that weren't dropped remove more than the threshold of
/// the section's text, so automatic mode turns the whole patch into suggestions.
/// </summary>
public sealed record ValidatedPatch(bool Changed, string Summary, IReadOnlyList<ValidatedEdit> Edits, bool LargeDeletion);
