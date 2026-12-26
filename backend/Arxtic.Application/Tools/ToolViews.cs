using System.Text.Json.Nodes;
using Arxtic.Application.Collaboration.Comments;
using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.Sources;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using static Jagveer.Platform.Runtime.Tools.ToolSchema;

namespace Arxtic.Application.Tools;

/// <summary>A suggestion as tools show it (C12 <c>Suggestion</c>).</summary>
public sealed record ToolSuggestion(
    Guid Id, Guid DocumentId, Guid? SectionId, ToolAuthor Author, string Summary, SuggestionStatus Status, DateTime CreatedAt,
    DateTime? ResolvedAt, IReadOnlyList<ToolSuggestionEdit> Edits, IReadOnlyList<string> Blocks)
{
    public static ToolSuggestion From(SuggestionView view, bool hideSourceUrls = false) => new(
        view.Id, view.DocumentId, view.SectionId, new ToolAuthor(view.Author.Kind, view.Author.UserId, view.Author.Name), view.Summary,
        view.Status, view.CreatedAt, view.ResolvedAt,
        view.Edits.Select(e => new ToolSuggestionEdit(e.Block, e.Op, e.Verdict, e.Reasons, e.Status,
            e.Citations.Select(c => new ToolCitation(c.SourceId, c.SectionId, ToolSource.Label(c.Name, hideSourceUrls),
                c.Quote, hideSourceUrls ? null : c.Url, c.Verified, c.Disagrees)).ToList(), e.Markdown)).ToList(),
        view.Blocks);

    /// <summary>Without the texts longer than <paramref name="limit"/> characters.</summary>
    public ToolSuggestion WithTextsUpTo(int limit) =>
        this with { Edits = Edits.Select(e => e.Markdown?.Length > limit ? e with { Markdown = null } : e).ToList() };
}

public sealed record ToolAuthor(SuggestionAuthorKind Kind, Guid? UserId, string Name);

public sealed record ToolSuggestionEdit(
    string Block, string Op, SuggestionEditVerdict Verdict, IReadOnlyList<string> Reasons, SuggestionEditStatus Status,
    IReadOnlyList<ToolCitation> Citations, string? Markdown);

public sealed record ToolCitation(Guid? SourceId, Guid? SectionId, string Name, string Quote, string? Url, bool Verified, bool Disagrees);

/// <summary>A comment thread as tools show it (C19.5 <c>CommentThread</c>).</summary>
public sealed record ToolThread(
    Guid Id, Guid DocumentId, CommentThreadStatus Status, ToolAnchor? Anchor, Guid? SuggestionId, ToolPerson CreatedBy,
    DateTime CreatedAt, DateTime? ResolvedAt, ToolPerson? Assignee, IReadOnlyList<ToolComment> Comments)
{
    public static ToolThread From(CommentThreadView view) => new(
        view.Id, view.DocumentId, view.Status,
        view.Anchor is { } anchor ? new ToolAnchor(anchor.Quote, anchor.Blocks, anchor.State) : null,
        view.SuggestionId, ToolPerson.From(view.CreatedBy), view.CreatedAt, view.ResolvedAt,
        view.Assignee is { } assignee ? ToolPerson.From(assignee) : null,
        view.Comments.Select(ToolComment.From).ToList());
}

public sealed record ToolAnchor(string Quote, IReadOnlyList<string> Blocks, CommentAnchorState State);

public sealed record ToolPerson(Guid Id, string Name, bool IsGuest)
{
    public static ToolPerson From(CommentPersonView view) => new(view.Id, view.Name, view.IsGuest);
}

public sealed record ToolComment(Guid Id, ToolPerson Author, string Body, DateTime CreatedAt, DateTime? EditedAt, bool Deleted, string? ViaAgent)
{
    public static ToolComment From(CommentView view) =>
        new(view.Id, ToolPerson.From(view.Author), view.Body, view.CreatedAt, view.EditedAt, view.Deleted, view.ViaAgent);
}

/// <summary>A live section as tools show it (C12 <c>LiveSection</c>).</summary>
public sealed record ToolSection(
    Guid Id, Guid DocumentId, string Title, string Instruction, LiveSectionMode Mode, ChangesMode Changes, RhythmView Rhythm,
    AddPosition AddPosition, LiveSectionStatus Status, LiveSectionState State, string? StateReason,
    IReadOnlyList<SectionInputView> Inputs, DateTime? LastRunAt, DateTime? LastChangedAt, IReadOnlyList<Guid> PendingSuggestionIds)
{
    public static ToolSection From(LiveSectionView view, bool hideSourceUrls = false) => new(
        view.Id, view.DocumentId, view.Title, view.Instruction, view.Mode, view.Changes, view.Rhythm, view.AddPosition, view.Status,
        view.State, hideSourceUrls ? null : view.StateReason,
        hideSourceUrls ? view.Inputs.Select(i => i with { Name = ToolSource.Label(i.Name, true) }).ToList() : view.Inputs,
        view.LastRunAt, view.LastChangedAt, view.PendingSuggestionIds);
}

/// <summary>A source as tools show it: never its connection settings, which can hold secrets.</summary>
public sealed record ToolSource(
    Guid Id, Guid ProjectId, string Name, ConnectorType Connector, string? Url, HealthStatus Health, DateTime? LastFetchedAt,
    DateTime? LastChangedAt)
{
    public static ToolSource From(Source source, bool hideSourceUrls = false) => new(
        source.Id, source.ProjectId, Label(source.Name, hideSourceUrls), source.ConnectorType,
        hideSourceUrls ? null : SourceLinks.UrlOf(source), source.HealthStatus, source.LastFetchedAtUtc, source.LastChangedAt);

    // A citation with no label can use its URL as the name. Sources are sometimes named after the URL too.
    internal static string Label(string name, bool hideSourceUrls) =>
        hideSourceUrls && Uri.TryCreate(name, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? "Source" : name;
}

/// <summary>The schemas of the shapes several tools return.</summary>
public static class ToolShapes
{
    public static JsonObject Suggestion() => Obj(
        Req("id", Id()),
        Req("documentId", Id()),
        Req("sectionId", OrNull(Id())),
        Req("author", Obj(
            Req("kind", OneOf(Names<SuggestionAuthorKind>())),
            Req("userId", OrNull(Id())),
            Req("name", Str()))),
        Req("summary", Str()),
        Req("status", OneOf(Names<SuggestionStatus>())),
        Req("createdAt", Timestamp()),
        Req("resolvedAt", OrNull(Timestamp())),
        Req("edits", List(Obj(
            Req("block", Str()),
            Req("op", OneOf(["replace", "insert_after", "insert_before", "delete", "insert"], "insert: the block itself is new, in a suggestion a person typed")),
            Req("verdict", OneOf(Names<SuggestionEditVerdict>())),
            Req("reasons", List(Str())),
            Req("status", OneOf(Names<SuggestionEditStatus>())),
            Req("citations", List(Citation())),
            Req("markdown", OrNull(Str("What it writes in the block's place, or beside it, while it waits. Null for a deletion, and when the answer has no room for it")))))),
        Req("blocks", List(Str(), description: "The document blocks that still hold it")));

    public static JsonObject Citation() => Obj(
        Req("sourceId", OrNull(Id())),
        Req("sectionId", OrNull(Id())),
        Req("name", Str()),
        Req("quote", Str()),
        Req("url", OrNull(Str())),
        Req("verified", Bool()),
        Req("disagrees", Bool("It says something else than the edit, which follows an input listed before it")));

    public static JsonObject Thread() => Obj(
        Req("id", Id()),
        Req("documentId", Id()),
        Req("status", OneOf(Names<CommentThreadStatus>())),
        Req("anchor", OrNull(Obj(
            Req("quote", Str()),
            Req("blocks", List(Str())),
            Req("state", OneOf(Names<CommentAnchorState>()))))),
        Req("suggestionId", OrNull(Id())),
        Req("createdBy", Person()),
        Req("createdAt", Timestamp()),
        Req("resolvedAt", OrNull(Timestamp())),
        Req("assignee", OrNull(Person())),
        Req("comments", List(Comment())));

    public static JsonObject Comment() => Obj(
        Req("id", Id()),
        Req("author", Person()),
        Req("body", Str(description: "Markdown; mentions are @[Name](arxtic-user:<id>)")),
        Req("createdAt", Timestamp()),
        Req("editedAt", OrNull(Timestamp())),
        Req("deleted", Bool()),
        Req("viaAgent", OrNull(Str(description: "The agent that wrote it for its author, by name; null when the author wrote it"))));

    public static JsonObject Person() => Obj(Req("id", Id()), Req("name", Str()), Req("isGuest", Bool()));

    public static JsonObject Section() => Obj(
        Req("id", Id()),
        Req("documentId", Id()),
        Req("title", Str()),
        Req("instruction", Str()),
        Req("mode", OneOf(Names<LiveSectionMode>())),
        Req("changes", OneOf(Names<ChangesMode>())),
        Req("rhythm", Obj(
            Req("kind", OneOf(Names<RhythmKind>())),
            Req("time", OrNull(Str(description: "HH:mm"))),
            Req("weekday", OrNull(OneOf(Names<DayOfWeek>()))),
            Req("timezone", Str()))),
        Req("addPosition", OneOf(Names<AddPosition>())),
        Req("status", OneOf(Names<LiveSectionStatus>())),
        Req("state", OneOf(Names<LiveSectionState>())),
        Req("stateReason", OrNull(Str())),
        Req("inputs", List(Obj(
            Req("kind", OneOf(Names<SectionInputKind>())),
            Req("sourceId", OrNull(Id())),
            Req("sectionId", OrNull(Id())),
            Req("name", Str()),
            Req("enabled", Bool())))),
        Req("lastRunAt", OrNull(Timestamp())),
        Req("lastChangedAt", OrNull(Timestamp())),
        Req("pendingSuggestionIds", List(Id())));

    public static JsonObject Run() => Obj(
        Req("id", Id()),
        Req("sectionId", Id()),
        Req("trigger", OneOf(Names<TriggerType>())),
        Req("status", OneOf(Names<SectionRunStatus>())),
        Req("startedAt", Timestamp()),
        Req("completedAt", OrNull(Timestamp())),
        Req("model", OrNull(Str())),
        Req("tokens", Count()),
        Req("suggestionId", OrNull(Id())),
        Req("error", OrNull(Str())));

    public static JsonObject Source() => Obj(
        Req("id", Id()),
        Req("projectId", Id()),
        Req("name", Str()),
        Req("connector", OneOf(Names<ConnectorType>())),
        Req("url", OrNull(Str())),
        Req("health", OneOf(Names<HealthStatus>())),
        Req("lastFetchedAt", OrNull(Timestamp())),
        Req("lastChangedAt", OrNull(Timestamp())));

    public static string[] Names<T>() where T : struct, System.Enum => System.Enum.GetNames<T>();
}
