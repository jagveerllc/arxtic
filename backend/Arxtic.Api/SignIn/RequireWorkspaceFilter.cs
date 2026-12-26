using System.Security.Claims;
using Arxtic.Application.Authorization;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.SignIn;

namespace Arxtic.Api.SignIn;

/// <summary>
/// Guards <c>/api/workspaces/{slug}/…</c>: the caller is a member (else 404), the plan includes Arxtic, and an API key is
/// the workspace's own. Roles are checked in the handlers.
/// </summary>
internal sealed class RequireWorkspaceFilter : IEndpointFilter
{
    public const string SlugRouteValue = "slug";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var services = http.RequestServices;
        var ct = http.RequestAborted;
        var slug = http.GetRouteValue(SlugRouteValue)!.ToString()!;
        if (http.User.IsKey())
        {
            var agent = await services.GetRequiredService<AgentCallers>().FindAsync(http.User, ct);
            if (!string.Equals(agent.WorkspaceSlug, slug, StringComparison.OrdinalIgnoreCase))
                throw new RuleException(404, "Workspace not found.");
            return await next(context);
        }
        var caller = await WorkspaceAccess.RequireAsync(
            services.GetRequiredService<IUserRepository>(), services.GetRequiredService<IAccessControlService>(),
            http.User.RequireSubject(), slug, WorkspacePermission.Read, ct);
        caller.Workspace.PlanAt(services.GetRequiredService<TimeProvider>()).RequireIncluded();
        return await next(context);
    }
}

/// <summary>
/// The project of the address is one of its workspace, after <see cref="RequireWorkspaceFilter"/>. The handlers check only
/// that the person may see it, so without this an API key would reach the projects of their other workspaces.
/// </summary>
internal sealed class RequireProjectAccessFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var services = http.RequestServices;
        var slug = http.GetRouteValue(RequireWorkspaceFilter.SlugRouteValue)!.ToString();
        var user = await services.GetRequiredService<IUserRepository>().GetBySubAsync(http.User.RequireSubject(), http.RequestAborted);
        var access = user is null || !Guid.TryParse(http.GetRouteValue("projectId")?.ToString(), out var projectId)
            ? null
            : await services.GetRequiredService<IAccessControlService>().GetProjectAccessAsync(user.Id, projectId, http.RequestAborted);
        if (access is null || !string.Equals(access.Workspace.Slug, slug, StringComparison.OrdinalIgnoreCase))
            throw new RuleException(404, "Project not found.");
        return await next(context);
    }
}

internal static class SignedIn
{
    /// <summary>The person's ID in Accounts. Endpoints that need sign-in always have one.</summary>
    public static string RequireSubject(this ClaimsPrincipal user) => user.FindFirstValue("sub")!;
}
