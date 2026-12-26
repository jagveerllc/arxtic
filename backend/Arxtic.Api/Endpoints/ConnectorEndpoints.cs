using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Connectors;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Google;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Jagveer.Platform.Runtime.RateLimits;
using Microsoft.Extensions.Options;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// The connector catalog and the way to a service's sign-in page and back (CONTRACTS C31.4, C33.4, C33.5), outside the
/// workspace prefix:
/// <list type="bullet">
/// <item><c>GET /api/connectors</c>: every connector this server has, with what its form, sign-in and hooks need.</item>
/// <item><c>GET /api/connectors/{provider}/authorize?projectId=</c>: for someone who may edit the project, the service's
/// sign-in address, which the web app opens in a window of its own.</item>
/// <item><c>GET /api/connectors/{provider}/callback?code&amp;state</c>: anonymous, since the flow's cookie names the person.
/// It checks that person's access again, stores the account and sends that window to the web app's <c>/connected</c>, which
/// tells the page it came from.</item>
/// </list>
/// The GitHub App has its own two routes (<see cref="GitHubAppEndpoints"/>).
/// </summary>
public static class ConnectorEndpoints
{
    public static void MapConnectorEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/connectors", Catalog)
           .RequireAuthorization();

        app.MapGet("/connectors/{provider}/authorize", Authorize)
           .RequireAuthorization()
           .LimitSensitive();

        app.MapGet("/connectors/{provider}/callback", Callback)
           .AllowAnonymous();
    }

    private static IResult Catalog(IConnectorFactory connectors) => Results.Ok(ConnectorCatalog.Describe(connectors));

    private static async Task<IResult> Authorize(
        string provider, Guid? projectId, HttpContext http, ClaimsPrincipal principal, ConnectTrips trips,
        IEnumerable<OAuthProvider> providers, CancellationToken cancellationToken)
    {
        if (!ConnectorProviders.TryParse(provider, out var type))
            return Results.NotFound();
        var trip = await trips.PlanAsync(principal, projectId, cancellationToken);
        var service = providers.FirstOrDefault(p => p.Id == ConnectorProviders.SlugOf(type))
                      ?? throw new CredentialKindNotAllowedException(type, CredentialKind.OAuth);
        if (!service.Configured)
            throw new ConnectorNotConfiguredException(type);

        var callback = trips.Address($"/api/connectors/{service.Id}/callback");
        return Results.Ok(new AuthorizeResponse(service.SignInUrl(callback, trips.Start(http, service.Id, callback, trip))));
    }

    private static async Task<IResult> Callback(
        string provider, HttpContext http, ConnectTrips trips, IEnumerable<OAuthProvider> providers, ProjectAccounts accounts,
        ILogger<ConnectTrips> logger, CancellationToken cancellationToken)
    {
        if (!ConnectorProviders.TryParse(provider, out var type)
            || providers.FirstOrDefault(p => p.Id == ConnectorProviders.SlugOf(type)) is not { } service)
            return Results.NotFound();

        var callback = trips.Address($"/api/connectors/{service.Id}/callback");
        var back = await trips.ReturnAsync(http, service.Id, callback, cancellationToken);
        if (back.Failure is not null)
            return back.Redirect(back.Failure);
        if (!service.Configured)
            return back.Redirect(ConnectFailure.NotConfigured);

        OAuthTokens tokens;
        OutsideProfile profile;
        IReadOnlyList<PickedFile>? picked = null;
        try
        {
            tokens = await service.ExchangeAsync(back.Code!, callback, back.Verifier!, cancellationToken);
            profile = await service.DescribeAsync(tokens, cancellationToken);
            if (service is IFilePicker picker)
                picked = await picker.PickedAsync(http.Request.Query["picked_file_ids"], tokens, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Never the service's text, which may echo what was sent.
            logger.LogWarning("{Provider} sign-in for project {ProjectId} failed ({Error})", type, back.Membership!.Project.Id, ex.GetType().Name);
            return back.Redirect(ConnectFailure.TokenExchangeFailed);
        }
        if (picked is { Count: 0 })
        {
            // No account will retain this grant. Revoke even if the browser leaves during cleanup.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await service.RevokeAsync(tokens, timeout.Token);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Failed to revoke unused {Provider} grant ({Error})", type, ex.GetType().Name);
            }
            return back.Redirect(ConnectFailure.Denied);
        }
        await accounts.ConnectAsync(back.Membership!, back.User!, type, profile, cancellationToken, tokens: tokens, picked: picked);
        return back.Redirect(null);
    }
}

/// <param name="AuthorizeUrl">Where the web app sends the browser.</param>
public sealed record AuthorizeResponse(string AuthorizeUrl);

/// <summary>Why a connect round trip failed (CONTRACTS C33.5): a fixed list, never the provider's own text.</summary>
public static class ConnectFailure
{
    public const string InvalidState = "invalid_state";
    public const string Forbidden = "forbidden";
    public const string Denied = "denied";
    public const string TokenExchangeFailed = "token_exchange_failed";
    public const string NotConfigured = "not_configured";
    public const string PendingApproval = "pending_approval";
}

/// <summary>What someone left for: kept in the flow's encrypted cookie while they are at the service.</summary>
public sealed record ConnectTrip(Guid ProjectId, string Sub);

/// <summary>What every way to a service and back has in common (CONTRACTS C33.5), the GitHub App's included.</summary>
public sealed class ConnectTrips(
    OutsideSignIn signIn, IUserRepository users, IAccessControlService access, IOptions<AppOptions> app, TimeProvider clock,
    ILogger<ConnectTrips> logger)
{
    public string Address(string path) => app.Value.BuildUrl(path);

    /// <summary>Checks that the person may connect an account to the project.</summary>
    public async Task<ConnectTrip> PlanAsync(ClaimsPrincipal principal, Guid? projectId, CancellationToken ct)
    {
        var sub = principal.RequireSubject();
        if (projectId is not { } id)
            throw new RuleException(400, "projectId is required.");

        // The same checks as workspace routes: access first, then what the server has set up.
        var (_, membership) = await ProjectAccess.RequireMembershipAsync(users, access, sub, id, WorkspacePermission.EditContent, ct);
        membership.Workspace.PlanAt(clock).RequireIncluded();
        return new ConnectTrip(id, sub);
    }

    public SignInTicket Start(HttpContext http, string provider, string callback, ConnectTrip trip) => signIn.Start(http, provider, callback, trip);

    /// <summary>The person is back. They may have lost access to the project meanwhile, so that is checked again.</summary>
    public async Task<ConnectReturn> ReturnAsync(HttpContext http, string provider, string callback, CancellationToken ct)
    {
        if (signIn.Return<ConnectTrip>(http, provider, callback) is not { } back)
        {
            // It must finish in the browser that started it, within ten minutes.
            logger.LogWarning("A {Provider} callback was refused: this browser didn't start it, or too long ago", provider);
            return new ConnectReturn(app.Value, provider, ConnectFailure.InvalidState);
        }

        var user = await users.GetBySubAsync(back.Purpose.Sub, ct);
        var membership = user is null ? null : await access.GetProjectAccessAsync(user.Id, back.Purpose.ProjectId, ct);
        if (membership is null || !WorkspacePermissions.CanEditContent(membership.Role))
        {
            logger.LogWarning("A {Provider} callback for project {ProjectId} was refused: the person can't edit it", provider, back.Purpose.ProjectId);
            return new ConnectReturn(app.Value, provider, ConnectFailure.Forbidden);
        }
        return new ConnectReturn(app.Value, provider, back.Code is null ? ConnectFailure.Denied : null)
        {
            Membership = membership, User = user, Code = back.Code, Verifier = back.Verifier
        };
    }
}

/// <summary>Someone back from a service. Without a <paramref name="Failure"/> it has a code and who may do what where.</summary>
public sealed record ConnectReturn(AppOptions App, string Provider, string? Failure)
{
    public ProjectMembership? Membership { get; init; }

    public User? User { get; init; }

    public string? Code { get; init; }

    public string? Verifier { get; init; }

    /// <summary>Sends the window to the web app's page that says how it went, there and where the person left from.</summary>
    public IResult Redirect(string? reason) => Results.Redirect(App.BuildUrl(
        $"/connected?connector={Provider}&result={(reason is null ? "connected" : $"error&reason={reason}")}"));
}
