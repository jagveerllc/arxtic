using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.LiveSections.Suggestions;

/// <summary>
/// A suggestion (CONTRACTS C12 <c>Suggestion</c>). <see cref="Blocks"/> are the document blocks where it waits;
/// <see cref="AlsoShownIn"/> how many other documents show its section, and change with it when it is accepted (0 for
/// guests and once it is resolved).
/// </summary>
public sealed record SuggestionView(
    Guid Id,
    Guid DocumentId,
    Guid? SectionId,
    SuggestionAuthorView Author,
    string Summary,
    SuggestionStatus Status,
    DateTime CreatedAt,
    DateTime? ResolvedAt,
    UserRef? ResolvedBy,
    IReadOnlyList<SuggestionEditView> Edits,
    IReadOnlyList<string> Blocks,
    RejectReason? RejectReason = null,
    int AlsoShownIn = 0);

public sealed record SuggestionAuthorView(SuggestionAuthorKind Kind, Guid? UserId, string Name);

/// <summary>
/// An edit (C12 <c>SuggestionEdit</c>). Dropped edits are never stored, so the verdict is Ok or Flagged.
/// <see cref="Blocks"/> are the document blocks it changed: its target, or those it inserted. <see cref="ConflictReason"/>:
/// why it couldn't be applied (<see cref="Documents.Collab.CollabConflictReasons"/>). <see cref="Markdown"/>: what it
/// writes in place of the block or beside it, while it waits (a person's as plain text); null for a deletion.
/// </summary>
public sealed record SuggestionEditView(
    string Block, string Op, SuggestionEditVerdict Verdict, IReadOnlyList<string> Reasons, IReadOnlyList<CitationView> Citations,
    SuggestionEditStatus Status, IReadOnlyList<string> Blocks, string? ConflictReason, string? Markdown);

/// <param name="Disagrees">It says something else than the edit: the edit follows an input listed before it.</param>
public sealed record CitationView(
    Guid? SourceId, Guid? SectionId, string Name, string Quote, string? Url, DateTimeOffset? FetchedAt, bool Verified, bool Disagrees = false);

public sealed class SuggestionViewBuilder(IUserRepository users, ISectionEmbedRepository embeds, ISuggestionRepository suggestions)
{
    public async Task<SuggestionView> ViewAsync(Suggestion suggestion, CancellationToken cancellationToken) =>
        (await ViewsAsync([suggestion], cancellationToken))[0];

    public async Task<IReadOnlyList<SuggestionView>> ViewsAsync(IReadOnlyList<Suggestion> list, CancellationToken cancellationToken)
    {
        var ids = list.SelectMany(s => new[] { s.ResolvedByUserId, s.AuthorUserId }).OfType<Guid>().Distinct().ToList();
        var people = ids.Count == 0 ? new Dictionary<Guid, UserRef>()
            : (await users.GetByIdsAsync(ids, cancellationToken)).ToDictionary(u => u.Id, UserRef.From);
        var waiting = list.Where(s => s.IsPending && s.SectionId is not null).ToList();
        var hosts = waiting.Count == 0 ? new Dictionary<Guid, IReadOnlyList<Guid>>()
            : await embeds.ListHostsAsync(waiting[0].WorkspaceId, waiting.Select(s => s.SectionId!.Value).ToHashSet(), cancellationToken);
        // People write theirs in the document, which has the only copy.
        var written = list.Where(s => s.IsPending && s.AuthorKind == SuggestionAuthorKind.Person).Select(s => s.Id).ToList();
        var changes = written.Count == 0 ? null : await suggestions.ListChangesAsync(written, cancellationToken);
        return list.Select(s => new SuggestionView(
            s.Id,
            s.DocumentId,
            s.SectionId,
            // A person's suggestion shows their name now; an agent's or the assistant's keeps its own ("Claude (Alice's agent)").
            new SuggestionAuthorView(s.AuthorKind, s.AuthorUserId,
                s.AuthorKind == SuggestionAuthorKind.Person && s.AuthorUserId is { } author && people.TryGetValue(author, out var who) ? who.Name : s.AuthorName),
            s.Summary,
            s.Status,
            s.CreatedAt,
            s.ResolvedAt,
            s.ResolvedByUserId is { } by ? people.GetValueOrDefault(by) ?? UserRef.Unknown(by) : null,
            s.Edits.OrderBy(e => e.Position).Select(e => new SuggestionEditView(
                e.Block, e.Op, e.Verdict, e.Reasons,
                e.Citations.Select(c => new CitationView(c.SourceId, c.SectionId, c.Name, c.Quote, c.Url, c.FetchedAt, c.Verified, c.Disagrees)).ToList(),
                e.Status, e.Blocks, e.ConflictReason,
                !s.IsPending || e.Status != SuggestionEditStatus.Pending || e.Op == "delete" ? null
                    : s.AuthorKind == SuggestionAuthorKind.Person ? TextOf(changes?[s.Id].FirstOrDefault(c => c.Block == e.Block))
                    : e.Markdown)).ToList(),
            s.Blocks,
            s.RejectReason,
            s.IsPending && s.SectionId is { } section ? hosts.GetValueOrDefault(section)?.Count ?? 0 : 0)).ToList();
    }

    /// <summary>The block's text with the change made; null when the change deletes it.</summary>
    private static string? TextOf(SuggestionChange? change) =>
        change is null or { Op: "delete" } ? null : string.Concat(change.Words.Where(w => w.Op != "delete").Select(w => w.Text));
}

/// <summary>409 <c>undo-expired</c>: an accept or reject can be taken back only for a few minutes, while its text is unchanged.</summary>
public sealed class UndoExpiredException()
    : ProblemException("undo-expired", 409, "Can't be undone any more",
        "The text changed since, or too much time has passed. The version history still has the earlier text.");

/// <summary>409 <c>suggestion-resolved</c>: the suggestion was already accepted, rejected, superseded or orphaned.</summary>
public sealed class SuggestionResolvedException(SuggestionStatus status, string? detail = null)
    : ProblemException("suggestion-resolved", 409, "Suggestion already resolved",
        detail ?? $"This suggestion is already {status.ToString().ToLowerInvariant()}; refresh to see the current changes.");

/// <summary>
/// 403 <c>needs-person</c>, through the tool layer only (C26): a machine-authored suggestion with a pending edit
/// the guardrails flagged waits for a person to accept it, so a token with <c>apply</c> can't accept what
/// <c>apply_edits</c> suggested instead.
/// </summary>
public sealed class SuggestionNeedsPersonException(IReadOnlyList<string> reasons)
    : ProblemException("needs-person", 403, "A person must accept this suggestion",
        $"A person must accept this suggestion in Arxtic: the guardrails flagged its changes ({string.Join(", ", reasons)}). It can still be rejected.")
{
    /// <summary>The reasons a person must accept it: those of its pending flagged edits; empty when it needs nobody.</summary>
    public static IReadOnlyList<string> Applies(Suggestion suggestion) =>
        suggestion.IsPending && suggestion.AuthorKind != SuggestionAuthorKind.Person
            ? suggestion.Edits
                .Where(e => e.Status == SuggestionEditStatus.Pending && e.Verdict == SuggestionEditVerdict.Flagged)
                .SelectMany(e => e.Reasons.DefaultIfEmpty("Flagged"))
                .Distinct(StringComparer.Ordinal)
                .ToList()
            : [];
}

/// <summary>422 <c>invalid-patch</c>: the blocks given to accept or reject don't hold the suggestion.</summary>
public sealed class InvalidPatchException(string detail) : ProblemException("invalid-patch", 422, "Invalid change", detail);
