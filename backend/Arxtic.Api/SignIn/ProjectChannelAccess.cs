using Arxtic.Application.Authorization;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Channels;

namespace Arxtic.Api.SignIn;

/// <summary>The project in the route, for people who may edit its content: they decide where its events are posted (CONTRACTS C47).</summary>
public sealed class ProjectChannelAccess(IUserRepository users, IAccessControlService access) : IChannelAccess
{
    public async Task<ChannelOwner> RequireAsync(HttpContext http, CancellationToken ct)
    {
        var projectId = Guid.Parse((string)http.GetRouteValue("projectId")!);
        var (_, membership) = await ProjectAccess.RequireMembershipAsync(
            users, access, http.User.RequireSubject(), projectId, WorkspacePermission.EditContent, ct);
        return new ChannelOwner(projectId, membership.Project.Name, SectionEvents.All);
    }
}
