using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.PublicPages;
using Jagveer.Platform.Runtime.RateLimits;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// What works without signing in (CONTRACTS C21, C22): public pages (<c>GET /api/public/{token}</c> and their images)
/// and signed file URLs (<c>GET /api/files/{fileId}?exp=&amp;sig=</c>). Public pages are never indexed, never cached
/// past a revalidation, send no referrer, and are limited per client address (<c>Public:RequestsPerMinutePerIp</c>).
/// </summary>
public static class PublicEndpoints
{
    public static void MapPublicEndpoints(this RouteGroupBuilder api)
    {
        var limits = ((IEndpointRouteBuilder)api).ServiceProvider.GetRequiredService<IOptions<PublicPagesOptions>>().Value;
        var pages = api.MapGroup("/public").AllowAnonymous().Limit("public-pages", limits.RequestsPerMinutePerIp);
        pages.MapGet("/{token}", GetPage);
        pages.MapGet("/{token}/files/{fileId:guid}", GetPageFile);

        api.MapGet("/files/{fileId:guid}", GetSignedFile).AllowAnonymous();
    }

    private static async Task<IResult> GetPage(string token, HttpContext http, IMediator mediator, CancellationToken ct)
    {
        var result = await mediator.Send(new GetPublicPageQuery(token, http.Request.Headers.IfNoneMatch.ToString()), ct);
        PageHeaders(http.Response);
        http.Response.Headers.ETag = result.ETag;
        return result.View is null ? Results.StatusCode(StatusCodes.Status304NotModified) : Results.Ok(result.View);
    }

    private static async Task<IResult> GetPageFile(string token, Guid fileId, HttpContext http, IMediator mediator, CancellationToken ct)
    {
        var file = await mediator.Send(new GetPublicFileQuery(token, fileId), ct);
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        // A cached image must be revalidated after an unpublish or instance shutdown.
        return DocumentEndpoints.Download(http, file, "private, no-cache");
    }

    private static async Task<IResult> GetSignedFile(
        Guid fileId, [FromQuery] string? exp, [FromQuery] string? sig, [FromQuery] string? member, HttpContext http, IMediator mediator, TimeProvider time, CancellationToken ct)
    {
        var signed = await mediator.Send(new GetSignedFileQuery(fileId, exp, sig, member == "true"), ct);
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        // Never cached past the URL's own expiry.
        var left = (long)Math.Clamp((signed.ExpiresAt - time.GetUtcNow()).TotalSeconds, 0, 3600);
        return DocumentEndpoints.Download(http, signed.File, $"private, max-age={left}");
    }

    private static void PageHeaders(HttpResponse response)
    {
        // Every poll revalidates, so nothing outlives an unpublish; no referrer leaks the token; never indexed.
        response.Headers.CacheControl = "no-cache";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    }
}
