using Jagveer.Platform.Runtime.Measurement;
using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.PublicPages;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Application.Documents.Sharing.Groups;
using Jagveer.Platform.Runtime.RateLimits;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// Sharing a document, for members, under <c>/api/workspaces/{slug}</c> (CONTRACTS C16.3, C16.8 to C16.10): who has access,
/// share candidates, shares, invitations by email, groups, whether it is restricted, the Signed link and the public
/// page. Any member reads; members who can edit change. docs/workspaces.md lists the routes and their problems.
/// </summary>
public static class SharingEndpoints
{
    public static void MapSharingEndpoints(this RouteGroupBuilder workspace)
    {
        var documents = workspace.MapGroup("/documents/{documentId:guid}");
        documents.MapGet("/sharing", GetSharing);
        // The two searches for people take the words in the body: they can be an email address, and URLs end up in logs.
        documents.MapPost("/share-candidates", ShareCandidates)
            .Limit("share-candidates", 30);
        documents.MapPut("/restricted", SetRestricted);
        documents.MapPost("/shares", CreateShare).MeasureOnSuccess("collaboration_enabled");
        documents.MapPost("/invitations", Invite).Limit("invitations", 30);
        workspace.MapDelete("/document-invitations/{invitationId:guid}", WithdrawInvitation);
        documents.MapPut("/link", SetLink);
        documents.MapDelete("/link", RevokeLink);
        documents.MapPut("/public-page", Publish);
        documents.MapDelete("/public-page", Unpublish);

        var shares = workspace.MapGroup("/document-shares");
        shares.MapPut("/{shareId:guid}", UpdateShare);
        shares.MapDelete("/{shareId:guid}", DeleteShare);

        // Groups (C16.8): Members and above read them and share with them; Owners and Admins manage them.
        documents.MapPost("/group-shares", CreateGroupShare).MeasureOnSuccess("collaboration_enabled");
        var groupShares = workspace.MapGroup("/document-group-shares");
        groupShares.MapPut("/{groupShareId:guid}", UpdateGroupShare);
        groupShares.MapDelete("/{groupShareId:guid}", DeleteGroupShare);

        var groups = workspace.MapGroup("/groups");
        groups.MapGet("", ListGroups);
        groups.MapPost("", CreateGroup);
        groups.MapGet("/{groupId:guid}", GetGroup);
        groups.MapPut("/{groupId:guid}", RenameGroup);
        groups.MapDelete("/{groupId:guid}", DeleteGroup);
        groups.MapPost("/{groupId:guid}/candidates", GroupCandidates)
            .Limit("share-candidates", 30);
        groups.MapPut("/{groupId:guid}/members/{userId:guid}", AddGroupMember);
        groups.MapDelete("/{groupId:guid}/members/{userId:guid}", RemoveGroupMember);
    }

    private static async Task<IResult> GetSharing(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetSharingQuery(principal.RequireSubject(), slug, documentId), ct));

    private static async Task<IResult> SetRestricted(
        string slug, Guid documentId, [FromBody] RestrictedRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new SetRestrictedCommand(principal.RequireSubject(), slug, documentId, request.Restricted), ct));

    private static async Task<IResult> ShareCandidates(
        string slug, Guid documentId, [FromBody] PeopleSearch search, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ShareCandidatesQuery(principal.RequireSubject(), slug, documentId, search.Q ?? string.Empty), ct));

    private static async Task<IResult> CreateShare(
        string slug, Guid documentId, [FromBody] ShareRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var share = await mediator.Send(new CreateShareCommand(principal.RequireSubject(), slug, documentId, request.UserId, request.Access), ct);
        return Results.Created($"/api/workspaces/{slug}/document-shares/{share.Id}", share);
    }

    private static async Task<IResult> Invite(
        string slug, Guid documentId, [FromBody] InvitationRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var invitation = await mediator.Send(
            new InviteByEmailCommand(principal.RequireSubject(), slug, documentId, request.Address ?? string.Empty, request.Access), ct);
        return Results.Created($"/api/workspaces/{slug}/document-invitations/{invitation.Id}", invitation);
    }

    private static async Task<IResult> WithdrawInvitation(
        string slug, Guid invitationId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new WithdrawInvitationCommand(principal.RequireSubject(), slug, invitationId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> UpdateShare(
        string slug, Guid shareId, [FromBody] ShareAccessRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new UpdateShareCommand(principal.RequireSubject(), slug, shareId, request.Access), ct));

    private static async Task<IResult> DeleteShare(
        string slug, Guid shareId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new DeleteShareCommand(principal.RequireSubject(), slug, shareId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> SetLink(
        string slug, Guid documentId, [FromBody] LinkRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(
            new SetLinkCommand(principal.RequireSubject(), slug, documentId, request.Access, request.ExpiresAt, request.Rotate ?? false), ct));

    private static async Task<IResult> RevokeLink(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new RevokeLinkCommand(principal.RequireSubject(), slug, documentId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Publish(
        string slug, Guid documentId, [FromBody] PublicPageRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new SetPublicPageCommand(
            principal.RequireSubject(), slug, documentId, request.ShowCitations ?? false, request.ShowWaiting ?? false, request.ExpiresAt), ct));

    private static async Task<IResult> Unpublish(string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new UnpublishCommand(principal.RequireSubject(), slug, documentId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateGroupShare(
        string slug, Guid documentId, [FromBody] GroupShareRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var share = await mediator.Send(new CreateGroupShareCommand(principal.RequireSubject(), slug, documentId, request.GroupId, request.Access), ct);
        return Results.Created($"/api/workspaces/{slug}/document-group-shares/{share.Id}", share);
    }

    private static async Task<IResult> UpdateGroupShare(
        string slug, Guid groupShareId, [FromBody] ShareAccessRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new UpdateGroupShareCommand(principal.RequireSubject(), slug, groupShareId, request.Access), ct));

    private static async Task<IResult> DeleteGroupShare(
        string slug, Guid groupShareId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new DeleteGroupShareCommand(principal.RequireSubject(), slug, groupShareId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ListGroups(string slug, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListShareGroupsQuery(principal.RequireSubject(), slug), ct));

    private static async Task<IResult> CreateGroup(
        string slug, [FromBody] GroupRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var group = await mediator.Send(new CreateShareGroupCommand(principal.RequireSubject(), slug, request.Name ?? string.Empty), ct);
        return Results.Created($"/api/workspaces/{slug}/groups/{group.Id}", group);
    }

    private static async Task<IResult> GetGroup(string slug, Guid groupId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetShareGroupQuery(principal.RequireSubject(), slug, groupId), ct));

    private static async Task<IResult> RenameGroup(
        string slug, Guid groupId, [FromBody] GroupRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new RenameShareGroupCommand(principal.RequireSubject(), slug, groupId, request.Name ?? string.Empty), ct));

    private static async Task<IResult> DeleteGroup(string slug, Guid groupId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new DeleteShareGroupCommand(principal.RequireSubject(), slug, groupId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> GroupCandidates(
        string slug, Guid groupId, [FromBody] PeopleSearch search, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GroupCandidatesQuery(principal.RequireSubject(), slug, groupId, search.Q ?? string.Empty), ct));

    private static async Task<IResult> AddGroupMember(
        string slug, Guid groupId, Guid userId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new AddShareGroupMemberCommand(principal.RequireSubject(), slug, groupId, userId), ct));

    private static async Task<IResult> RemoveGroupMember(
        string slug, Guid groupId, Guid userId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new RemoveShareGroupMemberCommand(principal.RequireSubject(), slug, groupId, userId), ct);
        return Results.NoContent();
    }

    /// <summary>A group's name: trimmed onto one line, 1 to 64 characters.</summary>
    public sealed record GroupRequest(string? Name);

    /// <summary><c>access</c> is View or Comment, or Edit on a restricted document; else 422 <c>share-level-not-allowed</c>.</summary>
    public sealed record GroupShareRequest(Guid GroupId, DocumentAccessLevel Access);

    /// <summary>The whole page: <c>showCitations</c> or <c>showWaiting</c> left out is off; <c>expiresAt</c> left out or null means no expiry.</summary>
    public sealed record PublicPageRequest(bool? ShowCitations, bool? ShowWaiting, DateTimeOffset? ExpiresAt);

    /// <summary>Whether only the people named on the document can open it.</summary>
    public sealed record RestrictedRequest(bool Restricted);

    public sealed record PeopleSearch(string? Q);

    public sealed record ShareRequest(Guid UserId, DocumentAccessLevel Access);

    public sealed record InvitationRequest(string? Address, DocumentAccessLevel Access);

    public sealed record ShareAccessRequest(DocumentAccessLevel Access);

    /// <summary>
    /// The whole link: <c>expiresAt</c> left out or null means no expiry; <c>rotate</c> replaces the token (and takes
    /// back what the old one gave).
    /// </summary>
    public sealed record LinkRequest(DocumentAccessLevel Access, DateTimeOffset? ExpiresAt, bool? Rotate);
}
