using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Documents.Reports;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// A document's weekly report (CONTRACTS C12.4), <c>/api/workspaces/{slug}/documents/{id}/report</c>, for members who can
/// edit the document.
/// </summary>
public static class WeeklyReportEndpoints
{
    public static void MapWeeklyReportEndpoints(this RouteGroupBuilder workspace)
    {
        var report = workspace.MapGroup("/documents/{documentId:guid}/report");
        report.MapGet("", async (string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
            Results.Ok(await mediator.Send(new GetWeeklyReportQuery(principal.RequireSubject(), slug, documentId), ct)));
        report.MapPut("", async (
            string slug, Guid documentId, [FromBody] SetWeeklyReportRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
            Results.Ok(await mediator.Send(new SetWeeklyReportCommand(
                principal.RequireSubject(), slug, documentId, request.Weekday, request.Time, request.Timezone, request.Readers), ct)));
        report.MapDelete("", async (string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        {
            await mediator.Send(new StopWeeklyReportCommand(principal.RequireSubject(), slug, documentId), ct);
            return Results.NoContent();
        });
    }

    public sealed record SetWeeklyReportRequest(DayOfWeek Weekday, string Time, string Timezone, IReadOnlyList<Guid> Readers);
}
