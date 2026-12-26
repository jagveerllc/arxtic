using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Arxtic.Tests.Collab;

/// <summary>
/// A stand-in for the collab service's internal API (CONTRACTS C7) on a real local port: it checks the bearer
/// secret, records every request, and answers each route with a fixed, contract-shaped response. <see cref="Answer"/>
/// replaces the response of the next requests, for error cases.
/// </summary>
public sealed class FakeCollabServer : IAsyncDisposable
{
    public const string BasePath = "/base";

    private readonly WebApplication _app;

    private FakeCollabServer(WebApplication app, string url)
    {
        _app = app;
        Url = url;
    }

    /// <summary>The server's root URL, without <see cref="BasePath"/>.</summary>
    public string Url { get; }

    public ConcurrentQueue<Recorded> Requests { get; } = new();

    /// <summary>The projection the routes answer with: <see cref="SampleProjection"/> unless a test sets another.</summary>
    public object Projection { get; set; } = SampleProjection;

    /// <summary>When set, answers every request instead of the route.</summary>
    public Func<HttpContext, Task>? Answer { get; set; }

    public sealed record Recorded(string Method, string Path, string Query, string? Authorization, string? ContentType, JsonElement? Body);

    public static async Task<FakeCollabServer> StartAsync(string secret)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        FakeCollabServer? server = null;

        app.UsePathBase(BasePath);
        app.Use(async (context, next) =>
        {
            JsonElement? body = null;
            if (context.Request.ContentLength > 0 || context.Request.Headers.TransferEncoding.Count > 0)
                body = (await JsonDocument.ParseAsync(context.Request.Body, new JsonDocumentOptions { MaxDepth = 1024 })).RootElement.Clone();
            server!.Requests.Enqueue(new Recorded(
                context.Request.Method,
                context.Request.PathBase + context.Request.Path,
                context.Request.QueryString.Value ?? string.Empty,
                context.Request.Headers.Authorization.FirstOrDefault(),
                context.Request.ContentType,
                body));

            if (context.Request.Headers.Authorization != $"Bearer {secret}")
            {
                await Problem(context, 401, "unauthorized", "Missing or wrong internal secret");
                return;
            }
            if (server.Answer is { } answer)
            {
                await answer(context);
                return;
            }
            await next(context);
        });

        app.MapPost("/internal/documents", () => Results.Json(new { projection = server!.Projection }, statusCode: 201));
        app.MapGet("/internal/documents/{id:guid}/projection", () => Results.Json(new { projection = server!.Projection }));
        app.MapPost("/internal/documents/{id:guid}/patch", () => Results.Json(new
        {
            applied = new[] { 0, 2 },
            conflicts = new[] { new { edit = 1, reason = "hash-mismatch" } },
            projection = server!.Projection,
            versions = new { before = new { id = BeforeVersion, number = 4 }, after = new { id = AfterVersion, number = 5 } }
        }));
        app.MapPost("/internal/documents/{id:guid}/suggestions/{sid:guid}/undo", () => Results.Json(new { reopenedBlocks = new[] { "p2" }, projection = server!.Projection }));
        app.MapPost("/internal/documents/{id:guid}/suggestions/{sid:guid}/resolve", () => Results.Json(new
        {
            remainingBlocks = new[] { "p3" },
            projection = server!.Projection
        }));
        app.MapPost("/internal/documents/{id:guid}/values", () => Results.Json(new { changed = 2 }));
        app.MapPost("/internal/documents/{id:guid}/live-sections", () => Results.Json(new { projection = server!.Projection }));
        app.MapPost("/internal/documents/{id:guid}/versions", () => Results.Json(new { id = AfterVersion, number = 7 }));
        app.MapPost("/internal/documents/{id:guid}/restore", () => Results.Json(new
        {
            version = new { id = AfterVersion, number = 8 },
            projection = server!.Projection
        }));
        app.MapGet("/internal/documents/{id:guid}/export", (string format) =>
            Results.Text(format == "html" ? "<h2>Pricing</h2>" : "## Pricing\n", format == "html" ? "text/html; charset=utf-8" : "text/markdown; charset=utf-8"));
        app.MapPost("/internal/import", () => Results.Json(new { json = new { type = "doc", content = Array.Empty<object>() } }));
        app.MapPost("/internal/documents/{id:guid}/disconnect", () => Results.NoContent());
        app.MapDelete("/internal/documents/{id:guid}", () => Results.NoContent());
        app.MapPost("/internal/workspaces/{id:guid}/disconnect", () => Results.NoContent());
        // ---- Access changes and public pages (C21) ----
        app.MapGet("/internal/documents/{id:guid}/render", (string view) => Results.Json(new
        {
            render = new { content = new { type = "doc", content = new[] { new { type = "paragraph" } } }, renderHash = $"hash-{view}" }
        }));

        await app.StartAsync();
        server = new FakeCollabServer(app, app.Urls.Single());
        return server;
    }

    public static readonly Guid BeforeVersion = Guid.Parse("11111111-1111-4111-8111-111111111111");
    public static readonly Guid AfterVersion = Guid.Parse("22222222-2222-4222-8222-222222222222");

    public static readonly object SampleProjection = new
    {
        v = 1,
        stateHash = "abc123",
        outline = new[] { new { block = "h1", level = 2, text = "Pricing" } },
        sections = Array.Empty<object>(),
        blocks = new[]
        {
            new { id = "h1", type = "heading", sectionId = (Guid?)null, text = "Pricing", markdown = "## Pricing", hash = "x1", pendingSuggestionIds = Array.Empty<Guid>() }
        },
        suggestions = Array.Empty<object>(),
        duplicateSectionIds = Array.Empty<Guid>(),
        wordCount = 1
    };

    public static Task Problem(HttpContext context, int status, string type, string detail) =>
        Results.Json(new { type, title = type, status, detail }, statusCode: status, contentType: "application/problem+json")
            .ExecuteAsync(context);

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
