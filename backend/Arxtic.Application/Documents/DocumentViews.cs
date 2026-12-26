using Arxtic.Application.Documents.Reviews;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;

namespace Arxtic.Application.Documents;

/// <summary>A person, as documents show them.</summary>
public sealed record UserRef(Guid Id, string Name)
{
    public static UserRef From(User user) => new(user.Id, user.DisplayName);

    /// <summary>For an id whose user no longer exists.</summary>
    public static UserRef Unknown(Guid id) => new(id, "Unknown user");
}

/// <summary>
/// A document in a list (CONTRACTS C12 <c>DocumentSummary</c>). <see cref="ChangesWaiting"/> counts its pending
/// suggestions and <see cref="StaleSections"/> its stale live sections.
/// </summary>
public sealed record DocumentSummaryView(
    Guid Id,
    Guid ProjectId,
    string Title,
    DateTime UpdatedAt,
    DateTime? LastEditedAt,
    UserRef? LastEditedBy,
    int LiveSectionCount,
    int ChangesWaiting,
    int StaleSections,
    DateTime? DeletedAt,
    string? TemplateKey,
    bool Restricted)
{
    /// <summary>Its review (C12.2); null while it has no owner and was never verified.</summary>
    public DocumentReviewView? Review { get; init; }
}

/// <summary>
/// One document (CONTRACTS C12 <c>Document</c>): the summary plus its brief, creator and the caller's
/// <see cref="Access"/>.
/// </summary>
public sealed record DocumentView(
    Guid Id,
    Guid ProjectId,
    string Title,
    DateTime UpdatedAt,
    DateTime? LastEditedAt,
    UserRef? LastEditedBy,
    int LiveSectionCount,
    int ChangesWaiting,
    int StaleSections,
    DateTime? DeletedAt,
    string? Brief,
    UserRef CreatedBy,
    DateTime CreatedAt,
    DocumentAccessLevel Access,
    string? TemplateKey,
    bool Restricted)
{
    /// <summary>Its review (C12.2); null while it has no owner and was never verified.</summary>
    public DocumentReviewView? Review { get; init; }

    /// <summary>What an import left out (a Word file's, CONTRACTS C24.1): at most 20; null, and left out, otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Warnings { get; init; }

    /// <summary>The sources a template made (CONTRACTS C14), in the create response only; null, and left out, otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LiveSections.Templates.TemplateSourceView>? CreatedSources { get; init; }
}

/// <summary>What a collab token request returns (CONTRACTS C6, C17).</summary>
public sealed record CollabTokenView(string Token, string Url, string DocumentName, DateTimeOffset ExpiresAt)
{
    /// <summary>The WebSocket path, on the page's origin.</summary>
    public const string Path = "/collab";

    /// <summary>
    /// The Hocuspocus document a token at <paramref name="level"/> opens: the reader document <c>view:&lt;id&gt;</c>
    /// for View (the accepted view without comments, C18), the full <c>doc:&lt;id&gt;</c> above it.
    /// </summary>
    public static string DocumentNameFor(Guid documentId, DocumentAccessLevel level) =>
        level == DocumentAccessLevel.View ? $"view:{documentId}" : $"doc:{documentId}";
}

/// <summary>
/// Builds document views: users by id, content summaries from the projections, the live sections' counts and the
/// reviews.
/// </summary>
public sealed class DocumentViewBuilder(
    IDocumentRepository documents, IUserRepository users, IDocumentLiveSections liveSections, DocumentReviewViews reviews)
{
    public async Task<IReadOnlyList<DocumentSummaryView>> SummariesAsync(
        IReadOnlyList<Document> list, CancellationToken cancellationToken)
    {
        var ids = list.Select(d => d.Id).ToList();
        var content = await documents.GetContentSummariesAsync(ids, cancellationToken);
        var counts = await liveSections.CountsAsync(ids, cancellationToken);
        var people = await UsersAsync(list.Select(d => d.LastEditedByUserId), cancellationToken);
        var review = await reviews.ForAsync(list, cancellationToken);
        return list.Select(d => Summary(d, content.GetValueOrDefault(d.Id), counts.GetValueOrDefault(d.Id), people) with
        {
            Review = review.GetValueOrDefault(d.Id)
        }).ToList();
    }

    public async Task<DocumentView> ViewAsync(Document document, DocumentAccessLevel access, CancellationToken cancellationToken)
    {
        var content = await documents.GetContentSummariesAsync([document.Id], cancellationToken);
        var counts = await liveSections.CountsAsync([document.Id], cancellationToken);
        var people = await UsersAsync([document.LastEditedByUserId, document.CreatedByUserId], cancellationToken);
        var summary = Summary(document, content.GetValueOrDefault(document.Id), counts.GetValueOrDefault(document.Id), people);
        return new DocumentView(
            summary.Id,
            summary.ProjectId,
            summary.Title,
            summary.UpdatedAt,
            summary.LastEditedAt,
            summary.LastEditedBy,
            summary.LiveSectionCount,
            summary.ChangesWaiting,
            summary.StaleSections,
            summary.DeletedAt,
            document.Brief,
            people.GetValueOrDefault(document.CreatedByUserId) ?? UserRef.Unknown(document.CreatedByUserId),
            document.CreatedAt,
            access,
            document.TemplateKey,
            document.Restricted)
        {
            Review = (await reviews.ForAsync([document], cancellationToken)).GetValueOrDefault(document.Id)
        };
    }

    private static DocumentSummaryView Summary(
        Document document, DocumentContentSummary? content, DocumentSectionCounts? counts, IReadOnlyDictionary<Guid, UserRef> people) =>
        new(
            document.Id,
            document.ProjectId,
            document.Title,
            document.UpdatedAt,
            document.LastEditedAt,
            document.LastEditedByUserId is { } editor ? people.GetValueOrDefault(editor) ?? UserRef.Unknown(editor) : null,
            content?.LiveSectionCount ?? 0,
            counts?.ChangesWaiting ?? 0,
            counts?.StaleSections ?? 0,
            document.DeletedAt,
            document.TemplateKey,
            document.Restricted);

    private async Task<IReadOnlyDictionary<Guid, UserRef>> UsersAsync(IEnumerable<Guid?> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.OfType<Guid>().Distinct().ToList();
        if (wanted.Count == 0)
            return new Dictionary<Guid, UserRef>();
        return (await users.GetByIdsAsync(wanted, cancellationToken)).ToDictionary(u => u.Id, UserRef.From);
    }
}
