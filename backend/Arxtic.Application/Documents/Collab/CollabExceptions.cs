using Arxtic.Application.Common;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Documents.Collab;

/// <summary>
/// 502 <c>collab-unavailable</c>: the collab service isn't configured, can't be reached, timed out, failed, or
/// rejected the internal secret. Clients may retry later.
/// </summary>
public sealed class CollabUnavailableException : ProblemException
{
    public const string ProblemType = "collab-unavailable";

    public CollabUnavailableException(string detail)
        : base(ProblemType, 502, "Collab service unavailable", detail)
    {
    }

    /// <summary>The collab service was there but failed at this request: it answered 5xx, or not in time.</summary>
    public bool FailedAtThis { get; init; }

    /// <summary>The collab service isn't set up on this server (rather than unreachable): retrying can't help.</summary>
    public bool NotConfiguredHere { get; private init; }

    public static CollabUnavailableException NotConfigured(string setting) =>
        new($"Documents can't be edited because the collab service isn't configured on this server ({setting}).") { NotConfiguredHere = true };
}

/// <summary>The problem types the collab service's internal API answers with (RFC 9457 <c>type</c>).</summary>
public enum CollabErrorKind
{
    NotFound,
    InvalidRequest,
    Conflict,

    /// <summary>
    /// 409 <c>already-applied</c>: a change was re-sent with a suggestion id the collab service already applied (C7).
    /// Retrying after a 503 can get it; the change is in the document.
    /// </summary>
    AlreadyApplied,

    /// <summary>
    /// 413 <c>too-large-to-convert</c>: content past the collab service's structural cap (20,000 blocks), or too much
    /// for a conversion worker's memory. <see cref="CollabRequestException.Max"/> is the cap when it says.
    /// </summary>
    TooLargeToConvert,

    /// <summary>
    /// 404 <c>section-not-found</c>: a section render (C42.2) of a document whose view has no attached node for the
    /// section: unknown, detached, or itself a pending insertion.
    /// </summary>
    SectionNotFound
}

/// <summary>
/// The collab service refused a request (404 <c>not-found</c>, 400/422 <c>invalid-request</c>, 409 <c>conflict</c> or
/// <c>already-applied</c>, 413 <c>too-large-to-convert</c>). Callers handle the kinds they expect, or turn it into a
/// problem with <see cref="CollabRejection.ToProblem"/>.
/// </summary>
public sealed class CollabRequestException(CollabErrorKind kind, int status, string detail, long? max = null, string? reason = null)
    : Exception($"The collab service answered {status} ({kind}): {detail}")
{
    /// <summary>The <see cref="Reason"/> of a direct patch refused for removing too much of its section (C7).</summary>
    public const string LargeDeletionReason = "large-deletion";

    public CollabErrorKind Kind { get; } = kind;
    public int Status { get; } = status;
    public string Detail { get; } = detail;

    /// <summary>The problem's <c>max</c> member, when it has one (the limit a 413 hit).</summary>
    public long? Max { get; } = max;

    /// <summary>The problem's <c>reason</c> member, when it has one.</summary>
    public string? Reason { get; } = reason;

    /// <summary>
    /// 409 <c>conflict</c> with reason <c>large-deletion</c>: a direct patch would remove more of its section than its
    /// <c>maxDeletionShare</c>, so nothing of it was applied (C7, C8).
    /// </summary>
    public bool IsLargeDeletion => Kind == CollabErrorKind.Conflict && Reason == LargeDeletionReason;

    /// <summary>The <see cref="Reason"/> of a comment anchor whose text changed or whose block is gone (C19.3).</summary>
    public const string AnchorMovedReason = "anchor-moved";

    /// <summary>409 <c>conflict</c> with reason <c>anchor-moved</c>: retry with points computed again (C19.3).</summary>
    public bool IsAnchorMoved => Kind == CollabErrorKind.Conflict && Reason == AnchorMovedReason;

    /// <summary>The <see cref="Reason"/> of an undo that comes too late (C7).</summary>
    public const string TooLateReason = "too-late";

    /// <summary>409 <c>conflict</c> with reason <c>too-late</c>: the accept or reject can't be taken back any more.</summary>
    public bool IsTooLate => Kind == CollabErrorKind.Conflict && Reason == TooLateReason;
}

/// <summary>
/// A refusal of the collab service as a problem the client can act on:
/// <list type="bullet">
/// <item>422 <c>invalid-content</c>: the content couldn't be used (Markdown or HTML that doesn't convert, for
/// example). The detail includes the collab service's reason.</item>
/// <item>409 <c>document-conflict</c>: the document changed in a way that conflicts with the request; retrying may
/// work.</item>
/// <item>404 <c>content-not-found</c>: the collab service has no content for the document.</item>
/// <item>413 <c>too-large-to-convert</c>: the content is too big to turn into a document; <c>max</c> when the collab
/// service gave its limit.</item>
/// <item>404 <c>section-not-found</c>: the document has no live section with that ID now (C42.2).</item>
/// </list>
/// </summary>
public sealed class CollabRejectedException : ProblemException
{
    public const string InvalidContent = "invalid-content";
    public const string DocumentConflict = "document-conflict";
    public const string ContentNotFound = "content-not-found";
    public const string TooLargeToConvert = "too-large-to-convert";
    public const string SectionNotFound = "section-not-found";

    /// <summary>Longest part of the collab service's reason passed on to the client.</summary>
    public const int MaxReasonLength = 300;

    public CollabRejectedException(string type, string title, int status, string detail)
        : base(type, status, title, detail)
    {
    }
}

public static class CollabRejection
{
    /// <summary>The problem to answer for <paramref name="refusal"/>; see <see cref="CollabRejectedException"/>.</summary>
    public static CollabRejectedException ToProblem(this CollabRequestException refusal) => refusal.Kind switch
    {
        CollabErrorKind.InvalidRequest => new CollabRejectedException(
            CollabRejectedException.InvalidContent, "Content rejected", 422,
            $"The content couldn't be used: {Reason(refusal)}"),
        CollabErrorKind.Conflict or CollabErrorKind.AlreadyApplied => new CollabRejectedException(
            CollabRejectedException.DocumentConflict, "Document changed", 409,
            "The document changed while this request was handled. Try again."),
        CollabErrorKind.TooLargeToConvert => new CollabRejectedException(
            CollabRejectedException.TooLargeToConvert, "Too large to convert", 413,
            "The content is too big to convert into a document. Split it into smaller files and try again.")
        {
            Extensions = refusal.Max is { } max ? new Dictionary<string, object?> { ["max"] = max } : new Dictionary<string, object?>()
        },
        CollabErrorKind.SectionNotFound => new CollabRejectedException(
            CollabRejectedException.SectionNotFound, "Section not found", 404,
            "The document has no live section with this ID now."),
        _ => new CollabRejectedException(
            CollabRejectedException.ContentNotFound, "Document content not found", 404,
            "The collab service has no content for this document.")
    };

    private static string Reason(CollabRequestException refusal)
    {
        var reason = string.IsNullOrWhiteSpace(refusal.Detail) ? "no reason given" : refusal.Detail.Trim();
        return reason.Length <= CollabRejectedException.MaxReasonLength
            ? reason
            : Documents.TextCut.Prefix(reason, CollabRejectedException.MaxReasonLength) + "…";
    }
}
