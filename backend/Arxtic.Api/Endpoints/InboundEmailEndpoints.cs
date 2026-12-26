using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Authorization;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.RateLimits;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// Inbound email (CONTRACTS C40).
/// <list type="bullet">
/// <item><c>POST /api/hooks/email</c> (anonymous, on the hooks group and its per-IP limit): a delivery in this server's
/// format, read up to <c>Sources:InboundEmail:MaxMessageBytes</c> (413 beyond), then <see cref="InboundEmailReceiver"/>.
/// While inbound email is off it answers a 404, as if absent. Accepted deliveries answer an empty <b>200</b>,
/// as every hook does: Postmark and Mailgun retry anything else for hours.</item>
/// <item><c>POST …/sources/{id}/inbound-address/rotate</c> (Edit): a new address; the old one stops at once.</item>
/// </list>
/// </summary>
public static class InboundEmailEndpoints
{
    /// <summary>The route, mapped on the anonymous hooks group (and its per-IP limit).</summary>
    public static RouteHandlerBuilder MapInboundEmailHook(this RouteGroupBuilder hooks) =>
        hooks.MapPost("/email", ReceiveAsync);

    /// <summary>The member route on one source, under the project's group.</summary>
    public static void MapInboundEmailEndpoints(this IEndpointRouteBuilder project) =>
        project.MapPost("/sources/{sourceId:guid}/inbound-address/rotate", RotateAsync)
            .RequireAuthorization()
            .LimitSensitive();

    private static async Task<IResult> ReceiveAsync(
        HttpContext http, IOptions<InboundEmailOptions> options, InboundEmailReceiver receiver, TimeProvider time, CancellationToken ct)
    {
        if (!options.Value.Enabled)
            throw new RuleException(404);
        var body = await HookEndpoints.ReadBodyAsync(http, options.Value.MaxMessageBytes, ct);
        return HookEndpoints.Answer(await receiver.ReceiveAsync(new InboundEmailRequest(HookEndpoints.Headers(http.Request), body, time.GetUtcNow()), ct));
    }

    [Authorize]
    private static async Task<IResult> RotateAsync(Guid projectId, Guid sourceId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var address = await mediator.Send(new RotateInboundAddressCommand(projectId, sourceId, principal.RequireSubject()), ct);
        return Results.Ok(new InboundAddressResponse(address));
    }

    /// <summary>
    /// <c>Source.inboundAddress</c> (C40.1) for each InboundEmail source among <paramref name="sources"/>: only for a
    /// caller who may edit the project's content, and only while inbound email is on. Empty otherwise.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<Guid, string>> AddressesAsync(
        HttpContext http, Guid projectId, IReadOnlyCollection<Source> sources, CancellationToken ct)
    {
        var services = http.RequestServices;
        var ids = sources.Where(s => s.ConnectorType == ConnectorType.InboundEmail).Select(s => s.Id).ToList();
        if (ids.Count == 0 || !services.GetRequiredService<IOptions<InboundEmailOptions>>().Value.Enabled)
            return new Dictionary<Guid, string>();

        var user = await services.GetRequiredService<IUserRepository>().GetBySubAsync(http.User.RequireSubject(), ct);
        var membership = user is null ? null : await services.GetRequiredService<IAccessControlService>().GetProjectAccessAsync(user.Id, projectId, ct);
        if (membership is null || !membership.Role.Allows(WorkspacePermission.EditContent))
            return new Dictionary<Guid, string>();
        return await services.GetRequiredService<InboundAddresses>().DisplayAsync(ids, ct);
    }

    /// <summary>
    /// The same for sources of any of a workspace's projects, read by a member whose <paramref name="role"/> the caller
    /// has already checked: only members who edit see the addresses.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<Guid, string>> AddressesAsync(
        IServiceProvider services, WorkspaceRole role, IReadOnlyCollection<Source> sources, CancellationToken ct)
    {
        var ids = sources.Where(s => s.ConnectorType == ConnectorType.InboundEmail).Select(s => s.Id).ToList();
        if (ids.Count == 0 || !role.Allows(WorkspacePermission.EditContent)
            || !services.GetRequiredService<IOptions<InboundEmailOptions>>().Value.Enabled)
            return new Dictionary<Guid, string>();
        return await services.GetRequiredService<InboundAddresses>().DisplayAsync(ids, ct);
    }

    /// <summary>The answer to a rotation: the new address.</summary>
    public sealed record InboundAddressResponse(string InboundAddress);
}
