using Arxtic.Application.Authorization;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Accounts;
using Arxtic.Tests.TestSupport;
using Jagveer.Platform.Runtime.SignIn;

namespace Arxtic.Tests.Fakes;

// Small in-memory repositories for handler and API tests. SaveChangesAsync only counts calls.

public sealed class InMemoryUserRepository : IUserRepository
{
    public List<User> Users { get; } = [];

    public InMemoryUserRepository(params User[] users) => Users.AddRange(users);

    public Task<User?> GetBySubAsync(string sub, CancellationToken cancellationToken = default) =>
        Task.FromResult(Users.FirstOrDefault(u => u.Sub == sub));
    public Task<User?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Users.FirstOrDefault(u => u.Id == id));
    public Task<IReadOnlyList<User>> ListBySubsAsync(IReadOnlyCollection<string> subs, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<User>>(Users.Where(u => subs.Contains(u.Sub)).ToList());
    public Task<IReadOnlyList<User>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<User>>(Users.Where(u => ids.Contains(u.Id)).ToList());
    public Task<IReadOnlyList<User>> ListByVerifiedEmailAsync(string email, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<User>>(Users.Where(u => u.EmailVerified && string.Equals(u.Email, email.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToList());
    public Task SeeNotificationsAsync(Guid id, DateTime now, CancellationToken cancellationToken = default)
    {
        SetNotifications(id, nameof(User.NotificationsSeenAt), now);
        return Task.CompletedTask;
    }

    public Task SetNotificationsMailedAsync(Guid id, DateTime to, CancellationToken cancellationToken = default)
    {
        SetNotifications(id, nameof(User.NotificationsMailedAt), to);
        return Task.CompletedTask;
    }

    private void SetNotifications(Guid id, string property, DateTime value)
    {
        if (Users.Find(u => u.Id == id) is { } user)
            typeof(User).GetProperty(property)!.SetValue(user, value);
    }
}

/// <summary>Nobody deleted their account.</summary>
public sealed class NoDeletedAccounts : IDeletedAccounts
{
    public Task<bool> ContainsAsync(string sub, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>People and workspaces of a sign-in, in memory. Workspaces that a token lists are added. Nobody is taken out of one
/// that it doesn't list, so a test can set memberships itself.</summary>
public sealed class InMemorySignInStore(InMemoryUserRepository users, InMemoryWorkspaceRepository workspaces) : ISignInStore
{
    public Task SaveAsync(SignedInPerson person, SignedInWorkspaces? news, CancellationToken ct)
    {
        lock (users)
        {
            if (users.Users.Find(u => u.Sub == person.Sub) is { } known)
                known.Update(person.Name, person.Email, person.EmailVerified, person.Picture);
            else
                users.Users.Add(new User(person.Sub, person.Name, person.Email, person.Picture, person.EmailVerified));
        }
        return news is null ? Task.CompletedTask : SaveWorkspacesAsync(person.Sub, news, ct);
    }

    public Task SaveWorkspacesAsync(string sub, SignedInWorkspaces news, CancellationToken ct)
    {
        lock (users)
        {
            var user = users.Users.Single(u => u.Sub == sub);
            foreach (var entry in news.Entries)
            {
                var workspace = workspaces.Workspaces.Find(w => w.ExternalId == entry.Id);
                if (workspace is null)
                    workspaces.Workspaces.Add(workspace = new Workspace(entry.Id, Enum.Parse<WorkspaceKind>(entry.Kind, ignoreCase: true),
                        entry.Name, entry.Slug, entry.Entitlements.Serialize(), entry.Revision));
                if (workspaces.RoleOf(workspace, user) is null)
                    workspaces.AddMember(workspace, user, Enum.Parse<WorkspaceRole>(entry.Role));
            }
        }
        return Task.CompletedTask;
    }
}

public sealed class InMemoryProjectRepository : IProjectRepository
{
    public List<Project> Projects { get; } = [];

    public InMemoryProjectRepository(params Project[] projects) => Projects.AddRange(projects);

    public Task<Project?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Projects.FirstOrDefault(p => p.Id == id));
    public Task<IReadOnlyList<Project>> ListByWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Project>>(Projects.Where(p => p.WorkspaceId == workspaceId).ToList());
    public Task<int> CountNonArchivedByWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Projects.Count(p => p.WorkspaceId == workspaceId && p.ArchivedAt is null));
    public Task AddAsync(Project project, CancellationToken cancellationToken = default)
    {
        Projects.Add(project);
        return Task.CompletedTask;
    }
    public Task ExecuteLockedAsync(Guid workspaceId, Func<CancellationToken, Task> action, CancellationToken cancellationToken = default) =>
        action(cancellationToken);
    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed class InMemoryWorkspaceRepository : IWorkspaceRepository
{
    public List<Workspace> Workspaces { get; } = [];
    public List<WorkspaceMember> Members { get; } = [];

    public Task<Workspace?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Workspaces.FirstOrDefault(w => w.Id == id));
    public Task<Workspace?> GetBySlugAsync(string slug, CancellationToken cancellationToken = default) =>
        Task.FromResult(Workspaces.FirstOrDefault(w => w.Slug == slug && !w.IsDeleted));
    public Task<IReadOnlyList<WorkspaceMembership>> ListForUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WorkspaceMembership>>(Members
            .Where(m => m.UserId == userId)
            .Select(m => (Member: m, Workspace: Workspaces.Single(w => w.Id == m.WorkspaceId)))
            .Where(x => !x.Workspace.IsDeleted)
            .Select(x => new WorkspaceMembership(x.Workspace, x.Member.Role))
            .ToList());
    public Task<WorkspaceMember?> GetMemberAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Members.FirstOrDefault(m => m.WorkspaceId == workspaceId && m.UserId == userId));
    public List<Guid> DocumentGuests { get; } = [];
    public Task<IReadOnlyList<Guid>> ListDocumentGuestsAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(DocumentGuests);

    public Task<IReadOnlyList<WorkspaceMember>> ListMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WorkspaceMember>>(Members.Where(m => m.WorkspaceId == workspaceId).ToList());
    /// <summary>Adds a Team with <paramref name="ownerId"/> as Owner and returns it.</summary>
    public Workspace AddTeam(string name, Guid ownerId, string plan = TestWorkspaces.Everything)
    {
        var team = TestWorkspaces.Team(name, plan: plan);
        Workspaces.Add(team);
        Members.Add(new WorkspaceMember(team.Id, ownerId, WorkspaceRole.Owner));
        return team;
    }

    public void AddMember(Workspace workspace, User user, WorkspaceRole role) =>
        Members.Add(new WorkspaceMember(workspace.Id, user.Id, role));

    public WorkspaceRole? RoleOf(Workspace workspace, User user) =>
        Members.FirstOrDefault(m => m.WorkspaceId == workspace.Id && m.UserId == user.Id)?.Role;
}

/// <summary>
/// <see cref="IAccessControlService"/> that gives the caller one role in every project's workspace, or no access.
/// </summary>
public sealed class FakeAccessControl(WorkspaceRole? role) : IAccessControlService
{
    public static FakeAccessControl Allow(WorkspaceRole role = WorkspaceRole.Owner) => new(role);
    public static FakeAccessControl Deny() => new(null);

    public Workspace Workspace { get; } = TestWorkspaces.Team("Fake");

    public Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, string slug, CancellationToken cancellationToken = default) =>
        Task.FromResult(role is { } r ? new WorkspaceMembership(Workspace, r) : null);
    public Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(role is { } r ? new WorkspaceMembership(Workspace, r) : null);
    public Task<ProjectMembership?> GetProjectAccessAsync(Guid userId, Guid projectId, CancellationToken cancellationToken = default) =>
        Task.FromResult(role is { } r ? new ProjectMembership(ProjectWith(projectId, "Fake", Workspace.Id, userId), Workspace, r) : null);

    /// <summary>A project that has the id a test asks for.</summary>
    public static Project ProjectWith(Guid id, string name, Guid workspaceId, Guid createdBy)
    {
        var project = new Project(name, workspaceId, createdBy);
        typeof(Project).GetProperty(nameof(Project.Id))!.SetValue(project, id);
        return project;
    }
}
