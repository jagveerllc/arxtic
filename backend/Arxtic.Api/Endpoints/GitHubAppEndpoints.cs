using System.Globalization;
using System.Security.Claims;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Jagveer.Platform.Runtime.RateLimits;
using Microsoft.Extensions.Options;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// Connecting a project to GitHub through the GitHub App (CONTRACTS C33.5, C35.2), and the App's webhook (C35.4).
/// <list type="bullet">
/// <item><c>GET /api/connectors/github/authorize?projectId=</c> answers the App's install page, or, for a project whose App
/// connection works, the App's user authorization, which refreshes the repositories the connection may read: GitHub sends
/// nobody back from the install page of an App that's already installed.</item>
/// <item><c>GET /api/connectors/github/setup?code&amp;installation_id&amp;setup_action&amp;state</c>, the App's callback
/// (anonymous; the flow's cookie names the person): the installation must be among the person's own (a forged
/// <c>installation_id</c> stores nothing) before it's stored, with its repositories the person can read, the only ones the
/// project's sources may read. Without <c>installation_id</c> it's the one the project already holds.</item>
/// <item><c>POST /api/hooks/github</c>: <see cref="GitHubAppHookReceiver"/>, on the hooks group.</item>
/// </list>
/// Failures come back as a fixed reason, never GitHub's own text.
/// </summary>
public static class GitHubAppEndpoints
{
    private const string Slug = "github";
    private const string SetupPath = "/api/connectors/github/setup";

    public static void MapGitHubAppEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/connectors/github/authorize", Authorize)
            .RequireAuthorization()
            .LimitSensitive();
        api.MapGet("/connectors/github/setup", Setup)
            .AllowAnonymous();
    }

    /// <summary>The App's webhook, mapped on the anonymous hooks group (and its per-IP limit).</summary>
    public static RouteHandlerBuilder MapGitHubAppHook(this RouteGroupBuilder hooks) =>
        hooks.MapPost("/github", ReceiveHookAsync);

    private static async Task<IResult> ReceiveHookAsync(HttpContext http, GitHubAppHookReceiver receiver, IOptions<SourceHooksOptions> options,
        TimeProvider time, CancellationToken ct)
    {
        var body = await HookEndpoints.ReadBodyAsync(http, options.Value.MaxBodyBytes, ct);
        return HookEndpoints.Answer(await receiver.ReceiveAsync(new HookRequest(HookEndpoints.Headers(http.Request), body, null, time.GetUtcNow()), ct));
    }

    private static async Task<IResult> Authorize(
        Guid? projectId, HttpContext http, ClaimsPrincipal principal, ConnectTrips trips, IProjectAccountRepository projects,
        IOptions<GitHubOptions> github, CancellationToken ct)
    {
        var trip = await trips.PlanAsync(principal, projectId, ct);
        var app = github.Value.App;
        if (!app.Configured)
            throw new ConnectorNotConfiguredException(ConnectorType.GitHub);

        var state = trips.Start(http, Slug, trips.Address(SetupPath), trip).State;
        var held = await projects.FindAsync(trip.ProjectId, ConnectorType.GitHub, ct);
        // Without redirect_uri GitHub uses the App's callback URL, the setup route (C35.1).
        return Results.Ok(new AuthorizeResponse(github.Value.Web(held is { RefusedAt: null }
            ? $"login/oauth/authorize?client_id={Uri.EscapeDataString(app.ClientId)}&state={state}"
            : $"apps/{Uri.EscapeDataString(app.Slug)}/installations/new?state={state}")));
    }

    private static async Task<IResult> Setup(
        string? installation_id, string? setup_action, HttpContext http, ConnectTrips trips, IProjectAccountRepository projects, ProjectAccounts accounts,
        IGitHubInstallations installations, IOptions<GitHubOptions> github, TimeProvider time, ILogger<GitHubAppHookReceiver> logger,
        CancellationToken ct)
    {
        var back = await trips.ReturnAsync(http, Slug, trips.Address(SetupPath), ct);
        if (!github.Value.App.Configured)
            return back.Redirect(ConnectFailure.NotConfigured);
        if (back.Membership is not { } membership)
            return back.Redirect(back.Failure);
        if (setup_action == "request")
            return back.Redirect(ConnectFailure.PendingApproval);
        if (back.Code is not { } code)
            return back.Redirect(back.Failure);

        // The App's user authorization sends no installation: that refreshes the one the project holds (C35.2).
        var projectId = membership.Project.Id;
        installation_id ??= (await projects.FindAsync(projectId, ConnectorType.GitHub, ct))?.ExternalId;
        if (!long.TryParse(installation_id, CultureInfo.InvariantCulture, out var installationId) || installationId <= 0)
            return back.Redirect(ConnectFailure.TokenExchangeFailed);

        GitHubInstallation? installation;
        try
        {
            installation = await installations.FindUsersInstallationAsync(code, installationId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Never GitHub's text, which may echo what was sent.
            logger.LogWarning("GitHub App setup for project {ProjectId}: the code exchange failed ({Error})", projectId, ex.GetType().Name);
            return back.Redirect(ConnectFailure.TokenExchangeFailed);
        }
        if (installation is null)
        {
            logger.LogWarning("GitHub App setup refused for project {ProjectId}: the installation isn't the person's", projectId);
            return back.Redirect(ConnectFailure.Forbidden);
        }

        var profile = new OutsideProfile(installation.Id.ToString(CultureInfo.InvariantCulture),
            $"GitHub ({(installation.AccountLogin.Length > 0 ? installation.AccountLogin : "App")})",
            GitHubAppRepositories.Metadata(installation, time.GetUtcNow()));
        await accounts.ConnectAsync(membership, back.User!, ConnectorType.GitHub, profile, ct);
        return back.Redirect(null);
    }
}
