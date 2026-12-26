using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Agents;
using Arxtic.Application.Projects.Commands;
using Arxtic.Application.Projects.Queries;
using Jagveer.Platform.Runtime.SignIn;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>Projects, under <c>/api/workspaces/{slug}</c>.</summary>
public static class ProjectEndpoints
{
    /// <summary>Maps the project routes on a workspace group and returns the <c>/projects/{projectId}</c> group.</summary>
    public static RouteGroupBuilder MapProjectEndpoints(this RouteGroupBuilder workspace)
    {
        workspace.MapGet("/projects", ListProjects).AllowKeys(AgentScopes.Read);
        workspace.MapPost("/projects", CreateProject).AllowKeys(AgentScopes.Apply);

        var project = workspace.MapGroup("/projects/{projectId:guid}")
            .AddEndpointFilter<RequireProjectAccessFilter>();
        project.MapGet("", GetProjectById).AllowKeys(AgentScopes.Read);
        project.MapPut("", UpdateProject);
        project.MapPost("/archive", ArchiveProject);
        project.MapPost("/unarchive", UnarchiveProject);
        return project;
    }

    [Authorize]
    private static async Task<IResult> CreateProject(
        string slug,
        [FromBody] CreateProjectRequest request,
        ClaimsPrincipal principal,
        IMediator mediator,
        CancellationToken cancellationToken)
    {
        var project = await mediator.Send(new CreateProjectCommand(principal.RequireSubject(), slug, request.Name, request.Description), cancellationToken);
        return Results.Ok(project);
    }

    [Authorize]
    private static async Task<IResult> ListProjects(
        string slug,
        ClaimsPrincipal principal,
        IMediator mediator,
        CancellationToken cancellationToken)
    {
        return Results.Ok(await mediator.Send(new ListWorkspaceProjectsQuery(principal.RequireSubject(), slug), cancellationToken));
    }

    [Authorize]
    private static async Task<IResult> GetProjectById(
        Guid projectId,
        ClaimsPrincipal principal,
        IMediator mediator,
        CancellationToken cancellationToken)
    {
        var project = await mediator.Send(new GetProjectByIdQuery(projectId, principal.RequireSubject()), cancellationToken);
        return project is null ? Results.NotFound() : Results.Ok(project);
    }

    [Authorize]
    private static async Task<IResult> UpdateProject(
        Guid projectId,
        [FromBody] UpdateProjectRequest request,
        ClaimsPrincipal principal,
        IMediator mediator,
        CancellationToken cancellationToken)
    {
        return Results.Ok(await mediator.Send(
            new UpdateProjectCommand(principal.RequireSubject(), projectId, request.Name, request.Description), cancellationToken));
    }

    [Authorize]
    private static async Task<IResult> ArchiveProject(
        Guid projectId,
        ClaimsPrincipal principal,
        IMediator mediator,
        CancellationToken cancellationToken)
    {
        return Results.Ok(await mediator.Send(new ArchiveProjectCommand(principal.RequireSubject(), projectId, Archive: true), cancellationToken));
    }

    [Authorize]
    private static async Task<IResult> UnarchiveProject(
        Guid projectId,
        ClaimsPrincipal principal,
        IMediator mediator,
        CancellationToken cancellationToken)
    {
        return Results.Ok(await mediator.Send(new ArchiveProjectCommand(principal.RequireSubject(), projectId, Archive: false), cancellationToken));
    }

    public sealed record CreateProjectRequest(string Name, string? Description);
    public sealed record UpdateProjectRequest(string Name, string? Description);
}
