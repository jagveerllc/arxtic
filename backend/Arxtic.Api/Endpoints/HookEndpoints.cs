using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Common;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Commands;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.RateLimits;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// Source hooks and check requests (CONTRACTS C32, C34).
/// <list type="bullet">
/// <item><b>Anonymous</b>, under <c>/api/hooks</c>: <c>POST s/{hookId}</c> and <c>POST s/{hookId}/{token}</c>. The
/// limit per address (<c>Sources:Hooks:RequestsPerMinutePerIp</c>, counted per route, so one client spamming a URL with
/// a token can't use up what the signed deliveries need) runs before anything is looked up, then the body is read up to
/// <c>Sources:Hooks:MaxBodyBytes</c>; <see cref="SourceHookReceiver"/> does the rest. A sender hears the status only,
/// never why: 200, 404 for every refusal, 413, 400 for a body cut off, or 429 with <c>Retry-After</c>. The app hooks
/// (GitHub, Slack, inbound mail) map one line each.</item>
/// <item><b>For members</b>, under <c>/api/workspaces/{slug}/projects/{projectId}/sources/{id}</c>: <c>POST check</c>
/// (Check now), and <c>GET</c>, <c>PUT</c>, <c>POST rotate</c> and <c>DELETE</c> on <c>hook</c>.</item>
/// </list>
/// </summary>
public static class HookEndpoints
{
    public const string HookPathPrefix = "/api/hooks/s/";

    /// <summary>The anonymous hook routes.</summary>
    public static void MapHookEndpoints(this RouteGroupBuilder api)
    {
        var perMinute = ((IEndpointRouteBuilder)api).ServiceProvider.GetRequiredService<IOptions<SourceHooksOptions>>().Value.RequestsPerMinutePerIp;
        var hooks = api.MapGroup("/hooks").AllowAnonymous().DisableAntiforgery();
        hooks.MapPost("/s/{hookId}", (string hookId, HttpContext http, CancellationToken ct) => ReceiveAsync(http, hookId, null, ct))
            .Limit("hooks", perMinute);
        hooks.MapPost("/s/{hookId}/{token}", (string hookId, string token, HttpContext http, CancellationToken ct) => ReceiveAsync(http, hookId, token, ct))
            .Limit("hooks-with-token", perMinute);
        hooks.MapGitHubAppHook().Limit("hooks-github", perMinute);
        hooks.MapSlackAppHook().Limit("hooks-slack", perMinute);
        hooks.MapInboundEmailHook().Limit("hooks-email", perMinute);
    }

    /// <summary>The member routes on one source, under the project's group.</summary>
    public static void MapSourceHookEndpoints(this IEndpointRouteBuilder project)
    {
        project.MapPost("/sources/{sourceId:guid}/check", RequestCheck)
            .RequireAuthorization()
            .LimitSensitive();

        project.MapGet("/sources/{sourceId:guid}/hook", GetHook).RequireAuthorization();
        project.MapPut("/sources/{sourceId:guid}/hook", PutHook).RequireAuthorization();
        project.MapPost("/sources/{sourceId:guid}/hook/rotate", RotateHook)
            .RequireAuthorization()
            .LimitSensitive();
        project.MapDelete("/sources/{sourceId:guid}/hook", DeleteHook).RequireAuthorization();
    }

    // ---- Anonymous ----

    private static async Task<IResult> ReceiveAsync(HttpContext http, string hookId, string? token, CancellationToken ct)
    {
        var services = http.RequestServices;
        var options = services.GetRequiredService<IOptions<SourceHooksOptions>>().Value;
        var body = await ReadBodyAsync(http, options.MaxBodyBytes, ct);
        var request = new HookRequest(Headers(http.Request), body, token, services.GetRequiredService<TimeProvider>().GetUtcNow());
        return Answer(await services.GetRequiredService<SourceHookReceiver>().ReceiveAsync(hookId, request, ct));
    }

    /// <summary>
    /// The answer for <paramref name="answer"/> (C34.5). Accepted is 200, not 202: Linear counts any other answer
    /// as a failed delivery (it retries, then may turn the webhook off), as Postmark and Mailgun do; GitHub, Jira and
    /// Slack take any 2xx.
    /// </summary>
    public static IResult Answer(HookAnswer answer) => answer.Kind switch
    {
        HookAnswerKind.Accepted => Results.Ok(),
        HookAnswerKind.TooManyRequests => throw new RateLimitedException(answer.RetryAfter ?? TimeSpan.FromMinutes(1)),
        HookAnswerKind.Failed => Results.StatusCode(StatusCodes.Status500InternalServerError),
        _ => throw new RuleException(404)
    };

    /// <summary>The request's headers, looked up case-insensitively; a repeated header's values joined with commas.</summary>
    public static IReadOnlyDictionary<string, string> Headers(HttpRequest request) =>
        request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The whole body (signatures are over these exact bytes). 413 when it's over <paramref name="maxBytes"/> (by its
    /// <c>Content-Length</c>, or as it's read), 400 when it can't be read to its end: the sender's connection broke, or
    /// the body is shorter than it said.
    /// </summary>
    public static async Task<byte[]> ReadBodyAsync(HttpContext http, int maxBytes, CancellationToken ct)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = maxBytes;
        if (http.Request.ContentLength > maxBytes)
            throw new RuleException(413);

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        try
        {
            while (await http.Request.Body.ReadAsync(chunk, ct) is > 0 and var read)
            {
                if (buffer.Length + read > maxBytes)
                    throw new RuleException(413);
                buffer.Write(chunk, 0, read);
            }
        }
        catch (IOException ex) when (ex is not BadHttpRequestException)
        {
            throw new RuleException(400);
        }
        return buffer.ToArray();
    }

    // ---- Members ----

    [Authorize]
    private static async Task<IResult> RequestCheck(Guid projectId, Guid sourceId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var result = await mediator.Send(new RequestSourceCheckCommand(projectId, sourceId, principal.RequireSubject()), ct);
        return Results.Json(new CheckRequestResponse(result.Outcome, result.JobId), statusCode: StatusCodes.Status202Accepted);
    }

    [Authorize]
    private static async Task<IResult> GetHook(
        Guid projectId, Guid sourceId, ClaimsPrincipal principal, IMediator mediator, IOptions<AppOptions> app, CancellationToken ct)
    {
        var details = await mediator.Send(new GetSourceHookQuery(projectId, sourceId, principal.RequireSubject()), ct);
        return Results.Ok(SourceHookResponse.From(details, app.Value));
    }

    [Authorize]
    private static async Task<IResult> PutHook(
        Guid projectId, Guid sourceId, [FromBody] PutSourceHookRequest request, ClaimsPrincipal principal, IMediator mediator,
        IOptions<AppOptions> app, CancellationToken ct)
    {
        var result = await mediator.Send(
            new PutSourceHookCommand(projectId, sourceId, request.Mode, request.Enabled, request.ProviderSecret, principal.RequireSubject()), ct);
        var response = SourceHookResponse.From(result.Details, app.Value);
        return result.Created ? Results.Json(response, statusCode: StatusCodes.Status201Created) : Results.Ok(response);
    }

    [Authorize]
    private static async Task<IResult> RotateHook(
        Guid projectId, Guid sourceId, ClaimsPrincipal principal, IMediator mediator, IOptions<AppOptions> app, CancellationToken ct)
    {
        var details = await mediator.Send(new RotateSourceHookCommand(projectId, sourceId, principal.RequireSubject()), ct);
        return Results.Ok(SourceHookResponse.From(details, app.Value));
    }

    [Authorize]
    private static async Task<IResult> DeleteHook(Guid projectId, Guid sourceId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new DeleteSourceHookCommand(projectId, sourceId, principal.RequireSubject()), ct);
        return Results.NoContent();
    }

    /// <summary>
    /// What <c>Source.hook</c> holds (C34.2) for each of <paramref name="sourceIds"/> that has a hook: nothing while
    /// hooks are off.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<Guid, SourceHookSummary>> SummariesAsync(
        IServiceProvider services, IReadOnlyCollection<Guid> sourceIds, CancellationToken ct)
    {
        if (!services.GetRequiredService<IOptions<SourceHooksOptions>>().Value.Enabled || sourceIds.Count == 0)
            return new Dictionary<Guid, SourceHookSummary>();
        var hooks = await services.GetRequiredService<ISourceHookStore>().ListBySourcesAsync(sourceIds, ct);
        return hooks.ToDictionary(h => h.Key, h => new SourceHookSummary(h.Value.Enabled, h.Value.Mode, h.Value.LastReceivedAt));
    }

    // ---- DTOs ----

    public sealed record CheckRequestResponse(CheckRequestOutcome Outcome, Guid? JobId);

    /// <summary><paramref name="Enabled"/> is true when left out.</summary>
    public sealed record PutSourceHookRequest(HookMode Mode, bool Enabled = true, string? ProviderSecret = null);

    /// <summary><c>Source.hook</c>: shown to every member, without the URL or the secret.</summary>
    public sealed record SourceHookSummary(bool Enabled, HookMode Mode, DateTime? LastReceivedAt);

    /// <summary>
    /// <c>SourceHook</c> (C34.2). <paramref name="UrlWithToken"/> is for senders that can only set a URL (Token mode
    /// only); <paramref name="Secret"/> is Arxtic's, so null in Linear mode, whose secret is Linear's.
    /// </summary>
    public sealed record SourceHookResponse(
        HookMode Mode,
        bool Enabled,
        string Url,
        string? UrlWithToken,
        string? Secret,
        string Instructions,
        DateTime? LastReceivedAt,
        DateTime? LastAcceptedAt,
        DateTime RotatedAt)
    {
        public static SourceHookResponse From(SourceHookDetails details, AppOptions app)
        {
            var hook = details.Hook;
            var url = app.BuildUrl(HookPathPrefix + hook.HookId);
            var secret = hook.Mode == HookMode.Linear ? null : details.Secret;
            return new SourceHookResponse(
                hook.Mode,
                hook.Enabled,
                url,
                hook.Mode == HookMode.Token && secret is not null ? $"{url}/{secret}" : null,
                secret,
                hook.Mode switch
                {
                    HookMode.GitHub => "github",
                    HookMode.Jira => "jira",
                    HookMode.Linear => "linear",
                    _ => "header"
                },
                hook.LastReceivedAt,
                hook.LastAcceptedAt,
                hook.RotatedAt);
        }
    }
}
