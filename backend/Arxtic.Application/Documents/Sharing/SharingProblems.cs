using Arxtic.Application.Common;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Documents.Sharing;

/// <summary>
/// 409 <c>document-in-trash</c>: sharing (C16.5), the public page (C21) and the review (C12.2) can't change while the
/// document is in the trash.
/// </summary>
public sealed class DocumentInTrashException(string detail = "Restore the document before changing who it's shared with.")
    : ProblemException("document-in-trash", 409, "Document in the trash", detail);

/// <summary>422 <c>share-not-needed</c>: the person's workspace role already gives at least that level.</summary>
public sealed class ShareNotNeededException()
    : ProblemException("share-not-needed", 422, "Share not needed", "This person already has at least that access through their role in the workspace.");

/// <summary>
/// 422 <c>share-level-not-allowed</c>: a level that this person, group or link can't have, or Comment on a public page.
/// </summary>
public sealed class ShareLevelNotAllowedException(string detail)
    : ProblemException("share-level-not-allowed", 422, "Access level not allowed", detail);

/// <summary>422 <c>invalid-expiry</c>: an expiry in the past or more than 365 days ahead.</summary>
public sealed class InvalidExpiryException()
    : ProblemException("invalid-expiry", 422, "Invalid expiry", "An expiry must be in the future and at most 365 days ahead.");

/// <summary>
/// 404 <c>link-not-found</c>: one answer for a link that is unknown, revoked or expired, or whose document can't be
/// opened through it, so a token's history isn't revealed.
/// </summary>
public sealed class LinkNotFoundException()
    : ProblemException("link-not-found", 404, "Link not found", "This link doesn't work any more. Ask the person who shared it for a new one.");
