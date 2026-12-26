using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Accounts;
using Jagveer.Platform.Runtime.Email;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.LiveSections.Notifications;

/// <summary>
/// The summary that a person asked for in Accounts (CONTRACTS C23.3), over all their workspaces: the changes that came and
/// still wait where they can edit, and what went into the documents they starred or opened lately. One entry for each
/// document. What they did themselves isn't news.
/// </summary>
public sealed class DigestWriter(
    IUserRepository users,
    IWorkspaceRepository workspaces,
    WorkspaceRefresh refresh,
    ISuggestionRepository suggestions,
    IDocumentRepository documents,
    IPersonalDocumentRepository personal,
    DocumentShareGrants shares,
    IOptions<AppOptions> app,
    TimeProvider clock) : IDigestWriter
{
    /// <summary>The most changes of a workspace that are read, and the most of a document that are listed.</summary>
    private const int MaxChanges = 200;
    private const int MaxLines = 5;

    public async Task<Digest?> WriteAsync(string sub, DigestWindow window, CancellationToken ct)
    {
        if (await users.GetBySubAsync(sub, ct) is not { } user)
            return null;
        await refresh.RefreshAsync(sub, ct);
        var (waiting, applied) = (new List<Entry>(), new List<Entry>());
        foreach (var (workspace, role) in await workspaces.ListForUserAsync(user.Id, ct))
        {
            if (!workspace.PlanAt(clock).Included)
                continue;
            if (role.Allows(WorkspacePermission.EditContent))
                waiting.AddRange(await WaitingAsync(user, workspace, role, window, ct));
            applied.AddRange(await AppliedAsync(user, workspace, role, window, ct));
        }
        if (waiting.Count + applied.Count == 0)
            return null;

        var waits = waiting.Sum(e => e.Changes.Count);
        return new Digest(string.Join(", and ", new[]
        {
            waits == 0 ? null : $"{Count(waits, "change waits", "changes wait")} for your review",
            applied.Count == 0 ? null : $"{Count(applied.Count, "document was", "documents were")} updated"
        }.OfType<string>()))
        {
            Items =
            [
                .. waiting.Select(e => Item($"{Count(e.Changes.Count, "change waits", "changes wait")} in", e, "?panel=changes")),
                .. applied.Select(e => Item($"{Count(e.Changes.Count, "update", "updates")} in", e, ""))
            ],
            Action = waiting.Select(e => e.Workspace.Slug).Distinct().ToList() is [var only]
                ? new EmailAction("Review the changes", app.Value.BuildUrl($"/w/{only}/review"))
                : new EmailAction("Open", app.Value.BuildUrl("/"))
        };
    }

    private async Task<IEnumerable<Entry>> WaitingAsync(User user, Workspace workspace, WorkspaceRole role, DigestWindow window, CancellationToken ct)
    {
        var hidden = await shares.HiddenFromAsync(workspace.Id, user.Id, role, ct, toEdit: true);
        var news = (await suggestions.ListWaitingAsync(workspace.Id, hidden, MaxChanges, ct))
            .Where(s => s.CreatedAt >= window.From.UtcDateTime && s.CreatedAt < window.To.UtcDateTime && s.AuthorUserId != user.Id).ToList();
        return Entries(workspace, news, await documents.GetByIdsAsync(news.Select(s => s.DocumentId).ToHashSet(), ct));
    }

    private async Task<IEnumerable<Entry>> AppliedAsync(User user, Workspace workspace, WorkspaceRole role, DigestWindow window, CancellationToken ct)
    {
        var hidden = await shares.HiddenFromAsync(workspace.Id, user.Id, role, ct);
        var theirs = (await personal.ListStarredAsync(user.Id, workspace.Id, hidden, DocumentVisit.KeptPerWorkspace, ct))
            .Concat(await personal.ListRecentAsync(user.Id, workspace.Id, hidden, DocumentVisit.KeptPerWorkspace, ct))
            .DistinctBy(d => d.Id).ToList();
        var news = (await suggestions.ListAppliedAsync(theirs.Select(d => d.Id).ToList(), window.From.UtcDateTime, window.To.UtcDateTime, ct))
            .Where(s => s.ResolvedByUserId != user.Id && s.AuthorUserId != user.Id).ToList();
        return Entries(workspace, news, theirs);
    }

    private static IEnumerable<Entry> Entries(Workspace workspace, IReadOnlyList<Suggestion> news, IReadOnlyList<Document> places) =>
        news.GroupBy(s => s.DocumentId).Join(places, s => s.Key, d => d.Id, (changes, document) => new Entry(workspace, document, [.. changes]));

    private EmailItem Item(string what, Entry entry, string query) =>
        new($"{what} {entry.Document.Title} · {entry.Workspace.Name}",
            string.Join('\n', entry.Changes.Select(s => s.Summary.Length > 0 ? s.Summary : $"Suggested by {s.AuthorName}").Distinct().Take(MaxLines)),
            app.Value.BuildUrl($"/w/{entry.Workspace.Slug}/d/{entry.Document.Id}{query}"));

    private static string Count(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";

    private sealed record Entry(Workspace Workspace, Document Document, IReadOnlyList<Suggestion> Changes);
}
