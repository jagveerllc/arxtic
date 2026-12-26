using Arxtic.Application.Sources.Hooks;
using Microsoft.Extensions.Options;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// <c>POST /api/hooks/slack</c>, the Slack app's Events API endpoint (CONTRACTS C38.3), on the anonymous hooks group
/// (and its per-IP limit): the body is read up to <c>Sources:Hooks:MaxBodyBytes</c>, then
/// <see cref="SlackAppHookReceiver"/> decides. A <c>url_verification</c> that verifies gets 200 <c>{"challenge"}</c>.
/// An accepted delivery gets a plain 200, as on the other hook routes: Slack asks for "an HTTP 200 OK for each event
/// you successfully receive", and anything it counts as a failure is retried and can get the subscription disabled.
/// Refusals are the usual 404, 413 and 429 (C34.5).
/// </summary>
public static class SlackHookEndpoints
{
    public static RouteHandlerBuilder MapSlackAppHook(this RouteGroupBuilder hooks) =>
        hooks.MapPost("/slack", ReceiveAsync);

    private static async Task<IResult> ReceiveAsync(HttpContext http, SlackAppHookReceiver receiver, IOptions<SourceHooksOptions> options,
        TimeProvider time, CancellationToken ct)
    {
        var body = await HookEndpoints.ReadBodyAsync(http, options.Value.MaxBodyBytes, ct);
        var answer = await receiver.ReceiveAsync(new HookRequest(HookEndpoints.Headers(http.Request), body, null, time.GetUtcNow()), ct);
        if (answer.Challenge is { } challenge)
            return Results.Json(new ChallengeResponse(challenge));
        return HookEndpoints.Answer(answer.Answer);
    }

    public sealed record ChallengeResponse(string Challenge);
}
