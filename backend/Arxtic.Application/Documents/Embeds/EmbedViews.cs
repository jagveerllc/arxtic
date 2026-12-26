using System.Text.Json;
using System.Text.Json.Serialization;
using Arxtic.Domain.LiveSections;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Embeds;

/// <summary>The <c>Embeds</c> configuration section: transclusion (CONTRACTS C42).</summary>
public sealed class EmbedsOptions
{
    public const string SectionName = "Embeds";

    /// <summary>How often an open document checks each visible embed for changes, in seconds: 10 to 300.</summary>
    public int PollSeconds { get; set; } = 30;
}

public sealed class EmbedsOptionsValidator : IValidateOptions<EmbedsOptions>
{
    public ValidateOptionsResult Validate(string? name, EmbedsOptions options) =>
        options.PollSeconds is < 10 or > 300
            ? ValidateOptionsResult.Fail("Embeds:PollSeconds must be 10 to 300.")
            : ValidateOptionsResult.Success;
}

/// <summary>Whether an embed shows its section (C42.6 <c>status</c>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EmbedStatus>))]
public enum EmbedStatus
{
    [JsonStringEnumMemberName("ok")] Ok,
    [JsonStringEnumMemberName("unavailable")] Unavailable
}

/// <summary>
/// Why an embed shows a placeholder (C42.5). Guests only ever get <see cref="NotAvailable"/>; the other two tell members,
/// who can open the section's document, what happened to it.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<EmbedReason>))]
public enum EmbedReason
{
    /// <summary>The section is unknown, in another workspace, in this document, or the caller can't read its document.</summary>
    [JsonStringEnumMemberName("not-available")] NotAvailable,

    /// <summary>Its document is in the trash (members).</summary>
    [JsonStringEnumMemberName("source-in-trash")] SourceInTrash,

    /// <summary>The section was detached or deleted from its document (members).</summary>
    [JsonStringEnumMemberName("section-removed")] SectionRemoved
}

/// <summary>
/// An embedded section as the caller may see it (C42.6 <c>SectionEmbedView</c>). <see cref="Content"/> is the section's
/// children in its document's reader view: no pending suggestion, no suggestion or comment mark, no comment. An
/// unavailable answer carries nothing beyond the section ID the host already holds: no title, content, document or
/// time.
/// </summary>
public sealed record SectionEmbedView(
    Guid SectionId,
    EmbedStatus Status,
    EmbedReason? Reason,
    string? Title,
    JsonElement? Content,
    string? RenderHash,
    DateTime? LastChangedAt,
    EmbedSourceView? Source,
    int PollSeconds);

/// <summary>The section's document, for a caller who may open it: its ID, title and where the web app opens it.</summary>
public sealed record EmbedSourceView(Guid DocumentId, string Title, string Url);

/// <summary>An embed route's answer: its ETag, and the view unless the caller's copy is still current (304).</summary>
public sealed record SectionEmbedResult(string ETag, SectionEmbedView? View);

/// <summary>A section the picker offers (C42.6 <c>EmbeddableSection</c>), with how many documents show it now, and what a live value says.</summary>
public sealed record EmbeddableSectionView(
    Guid SectionId,
    string Title,
    Guid DocumentId,
    string DocumentTitle,
    LiveSectionMode Mode,
    DateTime? LastChangedAt,
    int EmbeddedIn,
    string? Value = null);

/// <summary>The documents that show a section (C42.6 <c>embedded-in</c>).</summary>
public sealed record EmbeddedInView(IReadOnlyList<EmbeddedInDocumentView> Documents);

public sealed record EmbeddedInDocumentView(Guid Id, string Title);

/// <summary>
/// An embed on a public page (C42.5 <c>PublicPageView.embeds</c>): the section's title and its public view, or only
/// <c>{unavailable: true}</c>, with no reason.
/// </summary>
public sealed record PublicEmbedView(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Content,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Unavailable)
{
    public static readonly PublicEmbedView NotShown = new(null, null, true);
}
