using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Documents.Reviews;
using Jagveer.Platform.Runtime.RateLimits;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// Document reviews (CONTRACTS C12.2), under <c>/api/workspaces/{slug}</c>, for the workspace's members:
/// <list type="bullet">
/// <item><c>GET documents/{id}/review</c>: the state, intervals, history and what the caller may do.</item>
/// <item><c>PUT documents/{id}/review {ownerUserId, intervalDays}</c>: Owners and Admins.</item>
/// <item><c>POST documents/{id}/review/verify {note?}</c>: members who edit it; limited per person and document.</item>
/// <item><c>GET</c> and <c>PUT projects/{projectId}/review-settings {intervalDays}</c>: the project's default
/// interval; Owners and Admins change it.</item>
/// </list>
/// Each answers the review as it is after the change.
/// </summary>
public static class DocumentReviewEndpoints
{
    public static void MapDocumentReviewEndpoints(this RouteGroupBuilder workspace)
    {
        var documents = workspace.MapGroup("/documents/{documentId:guid}/review");
        documents.MapGet("", Get);
        documents.MapPut("", Update);
        documents.MapPost("/verify", Verify).Limit("verifications", 30);
    }

    public static void MapProjectReviewEndpoints(this RouteGroupBuilder project)
    {
        project.MapGet("/review-settings", GetProjectSettings).RequireAuthorization();
        project.MapPut("/review-settings", UpdateProjectSettings).RequireAuthorization();
    }

    private static async Task<IResult> Get(string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetDocumentReviewQuery(principal.RequireSubject(), slug, documentId), ct));

    private static async Task<IResult> Update(
        string slug, Guid documentId, [FromBody] UpdateDocumentReviewRequest request, ClaimsPrincipal principal, IMediator mediator,
        CancellationToken ct) =>
        Results.Ok(await mediator.Send(new UpdateDocumentReviewCommand(principal.RequireSubject(), slug, documentId, request.OwnerUserId, request.IntervalDays), ct));

    private static async Task<IResult> Verify(
        string slug, Guid documentId, [FromBody] VerifyDocumentRequest? request, ClaimsPrincipal principal, IMediator mediator,
        CancellationToken ct) =>
        Results.Ok(await mediator.Send(new VerifyDocumentCommand(principal.RequireSubject(), slug, documentId, request?.Note), ct));

    [Authorize]
    private static async Task<IResult> GetProjectSettings(Guid projectId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetProjectReviewSettingsQuery(principal.RequireSubject(), projectId), ct));

    [Authorize]
    private static async Task<IResult> UpdateProjectSettings(
        Guid projectId, [FromBody] UpdateProjectReviewSettingsRequest request, ClaimsPrincipal principal, IMediator mediator,
        CancellationToken ct) =>
        Results.Ok(await mediator.Send(new UpdateProjectReviewSettingsCommand(principal.RequireSubject(), projectId, request.IntervalDays, request.WeeklyChecks), ct));

    /// <summary>Both fields as given: null is nobody, and the project's interval.</summary>
    public sealed record UpdateDocumentReviewRequest(Guid? OwnerUserId, int? IntervalDays);

    public sealed record VerifyDocumentRequest(string? Note);

    /// <summary>Null for the built-in interval.</summary>
    public sealed record UpdateProjectReviewSettingsRequest(int? IntervalDays, bool WeeklyChecks);
}
