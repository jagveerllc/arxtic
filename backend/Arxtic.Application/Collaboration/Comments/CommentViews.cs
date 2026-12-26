using Arxtic.Application.Documents;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;

namespace Arxtic.Application.Collaboration.Comments;

/// <summary>A person as comments show them (C19.5 <c>UserRef &amp; {isGuest}</c>): a guest isn't a member of the workspace.</summary>
public sealed record CommentPersonView(Guid Id, string Name, bool IsGuest);

/// <summary>Where a thread is anchored: the stored quote, the blocks its marks were in, and whether they still are.</summary>
public sealed record CommentAnchorView(string Quote, IReadOnlyList<string> Blocks, CommentAnchorState State);

/// <summary>
/// One reaction to a comment (CONTRACTS C19.8 <c>CommentReaction</c>): how many people added it, whether the caller is
/// one of them, and the first <see cref="CommentViewBuilder.ReactionPeople"/> of them by name, oldest first.
/// </summary>
public sealed record CommentReactionView(string Reaction, int Count, bool Reacted, IReadOnlyList<UserRef> People);

/// <summary>
/// A comment (CONTRACTS C19.5 <c>Comment</c>). A deleted one has an empty body and no mentions or reactions.
/// <see cref="ViaAgent"/>: the agent that wrote it for its author, shown "via" that name; null when the author wrote it.
/// <see cref="Reactions"/>: in the order the web app offers them (C19.8).
/// </summary>
public sealed record CommentView(
    Guid Id,
    Guid ThreadId,
    CommentPersonView Author,
    string Body,
    DateTime CreatedAt,
    DateTime? EditedAt,
    bool Deleted,
    IReadOnlyList<UserRef> Mentions,
    string? ViaAgent,
    IReadOnlyList<CommentReactionView> Reactions);

/// <summary>
/// A thread (CONTRACTS C19.5 <c>CommentThread</c>), its comments oldest first. <see cref="Anchor"/> is null for a
/// document-level thread. <see cref="Assignee"/>: the person it is assigned to (C19.8), null when nobody is.
/// <see cref="CanResolve"/>: the caller may resolve it (its author, its assignee, or someone who can edit).
/// </summary>
public sealed record CommentThreadView(
    Guid Id,
    Guid DocumentId,
    CommentThreadStatus Status,
    CommentAnchorView? Anchor,
    Guid? SuggestionId,
    CommentPersonView CreatedBy,
    DateTime CreatedAt,
    UserRef? ResolvedBy,
    DateTime? ResolvedAt,
    CommentPersonView? Assignee,
    UserRef? AssignedBy,
    DateTime? AssignedAt,
    bool CanResolve,
    IReadOnlyList<CommentView> Comments);

/// <summary>Someone who can be mentioned (C19.5 <c>MentionCandidate</c>): no handles or emails.</summary>
public sealed record MentionCandidateView(Guid UserId, string Name, bool IsGuest);

/// <summary>
/// Builds thread and comment views: names by id, who is a guest of the document's workspace, and the comments'
/// reactions as the caller sees them.
/// </summary>
public sealed class CommentViewBuilder(IUserRepository users, IWorkspaceRepository workspaces, ICommentRepository comments)
{
    /// <summary>How many of a reaction's people are named (the web app's tooltip); the count holds the rest.</summary>
    public const int ReactionPeople = 10;

    public async Task<CommentThreadView> ThreadAsync(DocumentCaller caller, CommentThread thread, CancellationToken cancellationToken) =>
        (await ThreadsAsync(caller, [thread], cancellationToken))[0];

    public async Task<IReadOnlyList<CommentThreadView>> ThreadsAsync(
        DocumentCaller caller, IReadOnlyList<CommentThread> threads, CancellationToken cancellationToken)
    {
        var reactions = await ReactionsAsync(threads.SelectMany(t => t.Comments), cancellationToken);
        var people = await PeopleAsync(caller, threads.SelectMany(PeopleOf).Concat(PeopleOf(reactions)), cancellationToken);
        return threads.Select(t => View(caller, t, people, reactions)).ToList();
    }

    public async Task<CommentView> CommentAsync(DocumentCaller caller, Comment comment, CancellationToken cancellationToken)
    {
        var reactions = await ReactionsAsync([comment], cancellationToken);
        var people = await PeopleAsync(caller,
            [comment.AuthorUserId, .. comment.Mentions.Select(m => m.UserId), .. PeopleOf(reactions)], cancellationToken);
        return View(caller, comment, people, reactions);
    }

    private async Task<ILookup<Guid, CommentReaction>> ReactionsAsync(IEnumerable<Comment> of, CancellationToken cancellationToken)
    {
        var ids = of.Where(c => !c.IsDeleted).Select(c => c.Id).ToList();
        return (await comments.ListReactionsAsync(ids, cancellationToken)).ToLookup(r => r.CommentId);
    }

    private static IEnumerable<Guid> PeopleOf(CommentThread thread) =>
        new[] { thread.CreatedByUserId }
            .Concat(thread.ResolvedByUserId is { } by ? [by] : [])
            .Concat(thread.AssignedToUserId is { } to ? [to] : [])
            .Concat(thread.AssignedByUserId is { } from ? [from] : [])
            .Concat(thread.Comments.SelectMany(c => new[] { c.AuthorUserId }.Concat(c.Mentions.Select(m => m.UserId))));

    /// <summary>The people each reaction names: its first <see cref="ReactionPeople"/>.</summary>
    private static IEnumerable<Guid> PeopleOf(ILookup<Guid, CommentReaction> reactions) =>
        reactions.SelectMany(comment => comment.GroupBy(r => r.Reaction).SelectMany(r => r.Take(ReactionPeople).Select(x => x.UserId)));

    private static CommentThreadView View(
        DocumentCaller caller, CommentThread thread, IReadOnlyDictionary<Guid, CommentPersonView> people, ILookup<Guid, CommentReaction> reactions) =>
        new(
            thread.Id,
            thread.DocumentId,
            thread.Status,
            thread.IsAnchored ? new CommentAnchorView(thread.AnchorQuote ?? string.Empty, thread.AnchorBlocks, thread.AnchorState) : null,
            thread.SuggestionId,
            Person(people, thread.CreatedByUserId),
            thread.CreatedAt,
            thread.ResolvedByUserId is { } by ? Ref(Person(people, by)) : null,
            thread.ResolvedAt,
            thread.AssignedToUserId is { } to ? Person(people, to) : null,
            thread.AssignedByUserId is { } from ? Ref(Person(people, from)) : null,
            thread.AssignedAt,
            CanResolve(caller, thread),
            thread.Comments.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).Select(c => View(caller, c, people, reactions)).ToList());

    private static CommentView View(
        DocumentCaller caller, Comment comment, IReadOnlyDictionary<Guid, CommentPersonView> people, ILookup<Guid, CommentReaction> reactions) =>
        new(
            comment.Id,
            comment.ThreadId,
            Person(people, comment.AuthorUserId),
            comment.IsDeleted ? string.Empty : comment.Body,
            comment.CreatedAt,
            comment.EditedAt,
            comment.IsDeleted,
            comment.IsDeleted ? [] : comment.Mentions.Select(m => Ref(Person(people, m.UserId))).ToList(),
            comment.ViaAgent,
            comment.IsDeleted
                ? []
                : reactions[comment.Id]
                    .GroupBy(r => r.Reaction)
                    .OrderBy(g => CommentReactions.Order(g.Key))
                    .Select(g => new CommentReactionView(g.Key, g.Count(), g.Any(r => r.UserId == caller.User.Id),
                        g.Take(ReactionPeople).Select(r => Ref(Person(people, r.UserId))).ToList()))
                    .ToList());

    /// <summary>
    /// Its author and its assignee (while they may comment) and anyone who can edit may resolve a thread (C16.1, C19.8).
    /// </summary>
    public static bool CanResolve(DocumentCaller caller, CommentThread thread) =>
        caller.Level == DocumentAccessLevel.Edit
        || (caller.Level >= DocumentAccessLevel.Comment
            && (thread.CreatedByUserId == caller.User.Id || thread.AssignedToUserId == caller.User.Id));

    private static CommentPersonView Person(IReadOnlyDictionary<Guid, CommentPersonView> people, Guid id) =>
        people.GetValueOrDefault(id) ?? new CommentPersonView(id, UserRef.Unknown(id).Name, false);

    private static UserRef Ref(CommentPersonView person) => new(person.Id, person.Name);

    private async Task<IReadOnlyDictionary<Guid, CommentPersonView>> PeopleAsync(
        DocumentCaller caller, IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToList();
        var people = new Dictionary<Guid, CommentPersonView>();
        if (wanted.Count == 0)
            return people;
        foreach (var user in await users.GetByIdsAsync(wanted, cancellationToken))
        {
            var member = await workspaces.GetMemberAsync(caller.Workspace.Id, user.Id, cancellationToken);
            people[user.Id] = new CommentPersonView(user.Id, UserRef.From(user).Name, member is null);
        }
        return people;
    }
}
