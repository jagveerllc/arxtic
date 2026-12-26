using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Sharing;

/// <summary>
/// People the document could be shared with (CONTRACTS C16.4), for members who can manage sharing:
/// <list type="bullet">
/// <item>the workspace's members whose name starts with <see cref="Q"/> and to whom a share would give something: Viewers,
/// and Members for a restricted document, except those who already have the most a share gives;</item>
/// <item>plus the person whose verified email it is (an unverified or absent email never matches; that person redeems the
/// link instead).</item>
/// </list>
/// Only existing accounts. Emails are matched, never returned.
/// </summary>
public sealed record ShareCandidatesQuery(string Sub, string WorkspaceSlug, Guid DocumentId, string Q) : IRequest<IReadOnlyList<ShareCandidateView>>;

public sealed class ShareCandidatesQueryValidator : AbstractValidator<ShareCandidatesQuery>
{
    public ShareCandidatesQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Q).Must(q => q.Trim().Length is >= ShareCandidatesQueryHandler.MinQueryLength and <= 256)
            .WithMessage($"q must be {ShareCandidatesQueryHandler.MinQueryLength} to 256 characters.");
    }
}

public sealed class ShareCandidatesQueryHandler(
    IDocumentAccessResolver documentAccess,
    DocumentShareGrants grants,
    IUserRepository users,
    IWorkspaceRepository workspaces) : IRequestHandler<ShareCandidatesQuery, IReadOnlyList<ShareCandidateView>>
{
    public const int MinQueryLength = 3;

    /// <summary>The most members one search returns.</summary>
    public const int MaxMembers = 20;

    public async Task<IReadOnlyList<ShareCandidateView>> Handle(ShareCandidatesQuery request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        var document = caller.Document;
        var q = request.Q.Trim();

        var members = (await workspaces.ListMembersAsync(caller.Workspace.Id, cancellationToken)).ToDictionary(m => m.UserId, m => m.Role);
        var lacking = members.Where(m => !DocumentAccess.RoleGives(m.Value, document, ShareAccess.Edit)).Select(m => m.Key).ToList();
        var found = (lacking.Count == 0 ? [] : await users.GetByIdsAsync(lacking, cancellationToken))
            .Where(u => StartsWith(u.DisplayName, q))
            .OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Id)
            .Take(MaxMembers)
            .ToList();
        if (await ExactMatchAsync(users, q, cancellationToken) is { } exact && found.All(u => u.Id != exact.Id))
            found.Add(exact);

        var candidates = new List<ShareCandidateView>();
        foreach (var user in found.Where(u => u.Id != caller.User.Id))
        {
            WorkspaceRole? role = members.TryGetValue(user.Id, out var r) ? r : null;
            var current = DocumentAccess.Effective(role, document.Restricted, await grants.GrantAsync(document.Id, user.Id, cancellationToken));
            if (role is not null && current >= DocumentAccess.Effective(role, document.Restricted, ShareAccess.Edit))
                continue;
            candidates.Add(new ShareCandidateView(user.Id, user.DisplayName, role is not null, role, current));
        }
        return candidates;
    }

    /// <summary>
    /// The one person with this verified email; anything ambiguous matches nobody. Group candidates (C16.8) use it too.
    /// </summary>
    public static async Task<User?> ExactMatchAsync(IUserRepository users, string q, CancellationToken cancellationToken)
    {
        if (!q.Contains('@'))
            return null;
        var matches = await users.ListByVerifiedEmailAsync(q, cancellationToken);
        return matches.Count == 1 ? matches[0] : null;
    }

    public static bool StartsWith(string? value, string prefix) =>
        !string.IsNullOrEmpty(value) && prefix.Length > 0 && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}
