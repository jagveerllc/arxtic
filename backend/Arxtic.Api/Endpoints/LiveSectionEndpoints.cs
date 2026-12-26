using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Commands;
using Arxtic.Application.LiveSections.Queries;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.LiveSections.Templates;
using Arxtic.Domain.LiveSections;
using Jagveer.Platform.Runtime.RateLimits;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// Live sections, under <c>/api/workspaces/{slug}</c> (CONTRACTS C12): a document's sections, creating, reading,
/// changing and deleting one, Update now, its runs; suggestions (list, accept, reject, accept all, asking for a
/// review, entering suggesting mode); documents that need review; templates (the gallery, and a workspace's own: C14.1). Viewers read; Members and
/// above change. Notifications are in
/// <see cref="NotificationEndpoints"/>.
/// </summary>
public static class LiveSectionEndpoints
{
    public static void MapLiveSectionEndpoints(this RouteGroupBuilder workspace)
    {
        var documents = workspace.MapGroup("/documents");
        documents.MapGet("/{documentId:guid}/sections", ListSections);
        documents.MapPost("/{documentId:guid}/sections", CreateSection);

        var sections = workspace.MapGroup("/sections");
        sections.MapGet("/{sectionId:guid}", GetSection);
        sections.MapPut("/{sectionId:guid}", UpdateSection);
        sections.MapDelete("/{sectionId:guid}", DeleteSection);
        sections.MapPost("/{sectionId:guid}/run", RunSection);
        sections.MapPost("/{sectionId:guid}/keep", KeepSection);
        sections.MapGet("/{sectionId:guid}/runs", ListRuns);
        sections.MapPost("/{sectionId:guid}/suggestions/accept-all", AcceptAll);

        documents.MapGet("/{documentId:guid}/suggestions", ListSuggestions);
        documents.MapPost("/{documentId:guid}/review-request", RequestReview).Limit("review-requests", 10);
        documents.MapPost("/{documentId:guid}/person-suggestion", StartPersonSuggestion)
            .Limit("person-suggestions", 10);
        var suggestions = workspace.MapGroup("/suggestions");
        suggestions.MapPost("/{suggestionId:guid}/accept", Accept);
        suggestions.MapPost("/{suggestionId:guid}/reject", Reject);
        suggestions.MapPost("/{suggestionId:guid}/undo", Undo);
        suggestions.MapPut("/{suggestionId:guid}/reason", Explain);

        workspace.MapGet("/review", Review);
        workspace.MapGet("/health", Health);
        workspace.MapGet("/needs-review", NeedsReview);
        workspace.MapGet("/templates", ListTemplates);
        workspace.MapPut("/templates/{templateId:guid}", UpdateTemplate);
        workspace.MapDelete("/templates/{templateId:guid}", DeleteTemplate);
        documents.MapPost("/{documentId:guid}/template", SaveAsTemplate)
            .Limit("duplicates", 10);
    }

    private static async Task<IResult> ListSections(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListLiveSectionsQuery(principal.RequireSubject(), slug, documentId), ct));

    private static async Task<IResult> CreateSection(
        string slug, Guid documentId, [FromBody] CreateSectionRequest request, ClaimsPrincipal principal, IMediator mediator,
        CancellationToken ct)
    {
        var section = await mediator.Send(new CreateLiveSectionCommand(
            principal.RequireSubject(), slug, documentId, request.Title, request.Instruction, request.Mode, request.Changes,
            request.Rhythm?.ToRequest(), request.AddPosition, Inputs(request.Inputs), request.Placement?.ToRequest(), request.Model), ct);
        return Results.Created($"/api/workspaces/{slug}/sections/{section.Id}", section);
    }

    private static async Task<IResult> GetSection(
        string slug, Guid sectionId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetLiveSectionQuery(principal.RequireSubject(), slug, sectionId), ct));

    private static async Task<IResult> UpdateSection(
        string slug, Guid sectionId, [FromBody] UpdateSectionRequest request, ClaimsPrincipal principal, IMediator mediator,
        CancellationToken ct) =>
        Results.Ok(await mediator.Send(new UpdateLiveSectionCommand(
            principal.RequireSubject(), slug, sectionId, request.Title, request.Instruction, request.Mode, request.Changes,
            request.Rhythm?.ToRequest(), request.AddPosition, Inputs(request.Inputs), request.Status, Model: request.Model), ct));

    private static async Task<IResult> DeleteSection(
        string slug, Guid sectionId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new DeleteLiveSectionCommand(principal.RequireSubject(), slug, sectionId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RunSection(
        string slug, Guid sectionId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Accepted(value: await mediator.Send(new RunLiveSectionCommand(principal.RequireSubject(), slug, sectionId), ct));

    private static async Task<IResult> KeepSection(
        string slug, Guid sectionId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new KeepSectionCommand(principal.RequireSubject(), slug, sectionId), ct));

    private static async Task<IResult> ListRuns(
        string slug, Guid sectionId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListSectionRunsQuery(principal.RequireSubject(), slug, sectionId), ct));

    private static async Task<IResult> ListSuggestions(
        string slug, Guid documentId, [FromQuery] SuggestionStatus? status, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListSuggestionsQuery(principal.RequireSubject(), slug, documentId, status), ct));

    private static async Task<IResult> Accept(
        string slug, Guid suggestionId, [FromBody] ResolveRequest? request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ResolveSuggestionCommand(principal.RequireSubject(), slug, suggestionId, Accept: true, request?.Blocks), ct));

    private static async Task<IResult> Reject(
        string slug, Guid suggestionId, [FromBody] ResolveRequest? request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ResolveSuggestionCommand(principal.RequireSubject(), slug, suggestionId, Accept: false, request?.Blocks), ct));

    private static async Task<IResult> Undo(
        string slug, Guid suggestionId, [FromBody] ResolveRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new UndoSuggestionCommand(principal.RequireSubject(), slug, suggestionId, request.Blocks), ct));

    private static async Task<IResult> Explain(
        string slug, Guid suggestionId, [FromBody] ExplainRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ExplainRejectCommand(principal.RequireSubject(), slug, suggestionId, request.Reason), ct));

    private static async Task<IResult> AcceptAll(
        string slug, Guid sectionId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new AcceptAllSuggestionsCommand(principal.RequireSubject(), slug, sectionId), ct));

    private static async Task<IResult> StartPersonSuggestion(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new StartPersonSuggestionCommand(principal.RequireSubject(), slug, documentId), ct));

    private static async Task<IResult> RequestReview(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new RequestReviewCommand(principal.RequireSubject(), slug, documentId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Review(
        string slug, [FromQuery] int? limit, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListWaitingChangesQuery(principal.RequireSubject(), slug, limit ?? ListWaitingChangesQuery.MaxLimit), ct));

    private static async Task<IResult> Health(string slug, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetHealthQuery(principal.RequireSubject(), slug), ct));

    private static async Task<IResult> NeedsReview(string slug, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListNeedsReviewQuery(principal.RequireSubject(), slug), ct));

    private static async Task<IResult> ListTemplates(string slug, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListTemplatesQuery(principal.RequireSubject(), slug), ct));

    private static async Task<IResult> SaveAsTemplate(
        string slug, Guid documentId, [FromBody] TemplateRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var template = await mediator.Send(
            new SaveDocumentAsTemplateCommand(principal.RequireSubject(), slug, documentId, request.Name, request.Description), ct);
        return Results.Created($"/api/workspaces/{slug}/templates/{template.Id}", template);
    }

    private static async Task<IResult> UpdateTemplate(
        string slug, Guid templateId, [FromBody] TemplateRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new UpdateWorkspaceTemplateCommand(principal.RequireSubject(), slug, templateId, request.Name, request.Description), ct));

    private static async Task<IResult> DeleteTemplate(
        string slug, Guid templateId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new DeleteWorkspaceTemplateCommand(principal.RequireSubject(), slug, templateId), ct);
        return Results.NoContent();
    }

    /// <summary>A workspace template's name (one line, 1 to 100 characters) and description (at most 500).</summary>
    public sealed record TemplateRequest(string Name, string? Description);

    private static IReadOnlyList<SectionInputRequest>? Inputs(IReadOnlyList<SectionInputDto>? inputs) =>
        inputs?.Select(i => new SectionInputRequest(i.Kind, i.SourceId, i.SectionId, i.Enabled)).ToList();

    /// <summary>Without <c>blocks</c> the whole suggestion; with them only its edits on those blocks.</summary>
    public sealed record ResolveRequest(IReadOnlyList<string>? Blocks);

    public sealed record ExplainRequest(RejectReason Reason);

    /// <summary><c>time</c> is <c>HH:mm</c>; <c>timezone</c> an IANA id (UTC when omitted).</summary>
    public sealed record RhythmDto(RhythmKind Kind, string? Time, DayOfWeek? Weekday, string? Timezone)
    {
        public RhythmRequest ToRequest() => new(Kind, Time, Weekday, Timezone);
    }

    /// <summary><c>kind</c> Source with <c>sourceId</c>, or Section with <c>sectionId</c>; enabled unless <c>enabled</c> is false.</summary>
    public sealed record SectionInputDto(SectionInputKind Kind, Guid? SourceId, Guid? SectionId, bool? Enabled);

    /// <summary>One of <c>wrapBlocks</c>, <c>afterBlock</c> or <c>clientInserted: true</c>; none inserts at the end.</summary>
    public sealed record PlacementDto(IReadOnlyList<string>? WrapBlocks, string? AfterBlock, bool? ClientInserted)
    {
        public SectionPlacementRequest ToRequest() => new(WrapBlocks, AfterBlock, ClientInserted);
    }

    /// <summary>
    /// Omitted settings get their defaults: Keep current, Ask first, On change (UTC), Top, the server's default model.
    /// <c>model</c> is one of <c>GET /api/config</c>'s <c>settings.ai.models</c> (C51).
    /// </summary>
    public sealed record CreateSectionRequest(
        string? Title,
        string? Instruction,
        LiveSectionMode? Mode,
        ChangesMode? Changes,
        RhythmDto? Rhythm,
        AddPosition? AddPosition,
        IReadOnlyList<SectionInputDto>? Inputs,
        PlacementDto? Placement,
        string? Model = null);

    /// <summary>
    /// Omitted fields stay as they are; <c>inputs</c> replaces every input; <c>status</c> is Active or Paused;
    /// <c>model</c> is one of <c>GET /api/config</c>'s <c>settings.ai.models</c>, or empty for the server's default (C51).
    /// </summary>
    public sealed record UpdateSectionRequest(
        string? Title,
        string? Instruction,
        LiveSectionMode? Mode,
        ChangesMode? Changes,
        RhythmDto? Rhythm,
        AddPosition? AddPosition,
        IReadOnlyList<SectionInputDto>? Inputs,
        LiveSectionStatus? Status,
        string? Model = null);
}
