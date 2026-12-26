using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Collab;

/// <summary>
/// <see cref="ICollabClient"/> over HTTP (CONTRACTS C7): <c>Collab:Url</c> with
/// <c>Authorization: Bearer &lt;Collab:InternalSecret&gt;</c>, camelCase JSON, and RFC 9457 errors whose
/// <c>type</c> is <c>not-found</c>, <c>invalid-request</c> or <c>conflict</c>. Only a create is sent again here
/// (<see cref="CreateDocumentAsync"/>); whether the other calls are retried is their callers' decision.
/// </summary>
public sealed class HttpCollabClient(HttpClient http, IOptions<CollabOptions> options, ILogger<HttpCollabClient> logger) : ICollabClient
{
    /// <summary>Longest a call may take, reading the response included (export and import too).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Longest a create may take with the one time it's sent again (<see cref="CreateDocumentAsync"/>): within the
    /// 60 seconds a reverse proxy commonly allows a request (ingress-nginx's default), so the person still gets an
    /// answer from the API rather than the proxy's.
    /// </summary>
    public static readonly TimeSpan CreateBudget = TimeSpan.FromSeconds(55);

    /// <summary>The pause before a create is sent again.</summary>
    public static readonly TimeSpan CreateRetryPause = TimeSpan.FromSeconds(1);

    /// <summary>Largest response read (an exported document).</summary>
    public const long MaxResponseBytes = 64L * 1024 * 1024;

    /// <summary>The client settings the requests rely on: the timeout and the response size limit.</summary>
    public static void Configure(HttpClient client)
    {
        client.Timeout = Timeout;
        client.MaxResponseContentBufferSize = MaxResponseBytes;
    }

    /// <summary>The internal API never redirects; following one would send the secret elsewhere.</summary>
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    /// <summary>
    /// JSON nesting allowed both ways. A document nests up to doc-core's 64 levels, each an object and its
    /// <c>content</c> array, inside an envelope: far past System.Text.Json's default of 64.
    /// </summary>
    public const int MaxJsonDepth = 512;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        MaxDepth = MaxJsonDepth
    };

    /// <summary>
    /// Creates the document's content and version 1. The one call sent again: the collab service's create is safe to
    /// repeat (CONTRACTS C7 "Durable": one that failed stored nothing, one sent again after it succeeded answers with
    /// the stored document, and one still running is waited for). So when the collab service doesn't answer in time,
    /// can't be reached or answers 5xx (a busy host, a restart), it is sent once more after
    /// <see cref="CreateRetryPause"/>, within <see cref="CreateBudget"/> in all.
    /// </summary>
    public async Task<Projection> CreateDocumentAsync(
        Guid documentId, CollabContent? content, CollabCreateReason reason, CancellationToken cancellationToken = default)
    {
        var body = new CreateBody(documentId, content, reason);
        var response = await SendAsync<ProjectionBody>(HttpMethod.Post, "internal/documents", body, cancellationToken, sendAgainWithin: CreateBudget);
        return ReadProjection(response.Projection, documentId);
    }

    public async Task<Projection> GetProjectionAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<ProjectionBody>(HttpMethod.Get, $"internal/documents/{documentId}/projection", null, cancellationToken);
        return ReadProjection(response.Projection, documentId);
    }

    public async Task<CollabPatchResult> PatchAsync(Guid documentId, CollabPatchRequest request, CancellationToken cancellationToken = default)
    {
        request.EnsureValid();
        var response = await SendAsync<PatchBody>(HttpMethod.Post, $"internal/documents/{documentId}/patch", request, cancellationToken);
        return new CollabPatchResult(
            response.Applied ?? [], response.Conflicts ?? [], ReadProjection(response.Projection, documentId), response.Versions,
            response.Superseded ?? [], response.EditBlocks?.Select(b => (IReadOnlyList<string>)(b ?? [])).ToList())
        {
            Deletion = response.Deletion
        };
    }

    public async Task<CollabResolveResult> ResolveSuggestionAsync(
        Guid documentId, Guid suggestionId, CollabResolveRequest request, CancellationToken cancellationToken = default)
    {
        // The collab service refuses a resolve without blocks (C7): never sent.
        if (request.Blocks is not { Count: > 0 })
            throw new ArgumentException("A resolve names the blocks to resolve.", nameof(request));
        var response = await SendAsync<ResolveBody>(
            HttpMethod.Post, $"internal/documents/{documentId}/suggestions/{suggestionId}/resolve", request, cancellationToken);
        return new CollabResolveResult(
            response.RemainingBlocks ?? [], ReadProjection(response.Projection, documentId), response.Versions, response.ResolvedBlocks);
    }

    public async Task<CollabUndoResult> UndoSuggestionAsync(
        Guid documentId, Guid suggestionId, IReadOnlyList<string> blocks, Guid userId, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<UndoBody>(
            HttpMethod.Post, $"internal/documents/{documentId}/suggestions/{suggestionId}/undo", new { blocks, userId }, cancellationToken);
        return new CollabUndoResult(response.ReopenedBlocks, ReadProjection(response.Projection, documentId));
    }

    public async Task<Projection> AddLiveSectionAsync(Guid documentId, CollabLiveSectionRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<ProjectionBody>(HttpMethod.Post, $"internal/documents/{documentId}/live-sections", request, cancellationToken);
        return ReadProjection(response.Projection, documentId);
    }

    public async Task<Projection> RemoveLiveSectionAsync(Guid documentId, Guid sectionId, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<ProjectionBody>(
            HttpMethod.Delete, $"internal/documents/{documentId}/live-sections/{sectionId}", null, cancellationToken);
        return ReadProjection(response.Projection, documentId);
    }

    public async Task<int> SetValuesAsync(Guid documentId, IReadOnlyDictionary<Guid, string> values, CancellationToken cancellationToken = default) =>
        (await SendAsync<ValuesBody>(HttpMethod.Post, $"internal/documents/{documentId}/values", new { values }, cancellationToken)).Changed;

    public Task<CollabVersionRef> NameVersionAsync(Guid documentId, string name, Guid userId, CancellationToken cancellationToken = default) =>
        SendAsync<CollabVersionRef>(HttpMethod.Post, $"internal/documents/{documentId}/versions", new NameVersionBody("Named", name, userId), cancellationToken);

    public Task<CollabVersionRef> MakeReportAsync(Guid documentId, string name, CancellationToken cancellationToken = default) =>
        SendAsync<CollabVersionRef>(HttpMethod.Post, $"internal/documents/{documentId}/versions", new NameVersionBody("Report", name, null), cancellationToken);

    public async Task<CollabRestoreResult> RestoreAsync(Guid documentId, Guid versionId, Guid userId, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<RestoreBody>(
            HttpMethod.Post, $"internal/documents/{documentId}/restore", new RestoreRequestBody(versionId, userId), cancellationToken);
        return new CollabRestoreResult(response.Version, ReadProjection(response.Projection, documentId));
    }

    public async Task<CollabFile> ExportAsync(Guid documentId, CollabFormat format, string? fileUrl = null, CancellationToken cancellationToken = default)
    {
        if (format == CollabFormat.Docx)
            throw new ArgumentException("A DOCX export goes through ExportDocxAsync.", nameof(format));
        var path = $"internal/documents/{documentId}/export?format={(format == CollabFormat.Html ? "html" : "md")}";
        if (format == CollabFormat.Html && !string.IsNullOrEmpty(fileUrl))
            path += $"&fileUrl={Uri.EscapeDataString(fileUrl)}";
        using var response = await SendRawAsync(HttpMethod.Get, path, null, cancellationToken);
        var content = await ReadBodyAsync(response, cancellationToken);
        return new CollabFile(
            content,
            response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream",
            response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName);
    }

    public async Task<JsonElement> ImportAsync(CollabFormat format, string content, CancellationToken cancellationToken = default)
    {
        if (format == CollabFormat.Docx)
            throw new ArgumentException("A DOCX import goes through ImportDocxAsync.", nameof(format));
        var response = await SendAsync<ImportResponseBody>(HttpMethod.Post, "internal/import", new ImportBody(format, content), cancellationToken);
        return response.Json;
    }

    public async Task<CollabImportWithRefs> ImportWithRefsAsync(CollabFormat format, string content, CancellationToken cancellationToken = default)
    {
        if (format == CollabFormat.Docx)
            throw new ArgumentException("An archive imports Markdown and HTML files only.", nameof(format));
        var response = await SendAsync<ImportWithRefsResponseBody>(
            HttpMethod.Post, "internal/import", new ImportWithRefsBody(format, content, Refs: true), cancellationToken);
        return new CollabImportWithRefs(response.Json, response.Refs ?? []);
    }

    public async Task DisconnectAsync(Guid documentId, Guid? userId = null, DateTimeOffset? issuedBefore = null, CancellationToken cancellationToken = default)
    {
        using var _ = await SendRawAsync(
            HttpMethod.Post, $"internal/documents/{documentId}/disconnect", new DisconnectBody(userId, issuedBefore?.ToUnixTimeMilliseconds()), cancellationToken);
    }

    public async Task DeleteDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        using var _ = await SendRawAsync(HttpMethod.Delete, $"internal/documents/{documentId}", null, cancellationToken);
    }

    public async Task DisconnectWorkspaceUserAsync(Guid workspaceId, Guid userId, DateTimeOffset? issuedBefore = null, CancellationToken cancellationToken = default)
    {
        using var _ = await SendRawAsync(
            HttpMethod.Post, $"internal/workspaces/{workspaceId}/disconnect", new WorkspaceDisconnectBody(userId, issuedBefore?.ToUnixTimeMilliseconds()),
            cancellationToken);
    }

    // ---- Access changes and public pages (CONTRACTS C7, C16.7, C21) ----

    public async Task DisconnectUsersAsync(
        Guid documentId, IReadOnlyCollection<Guid> userIds, DateTimeOffset issuedBefore, CancellationToken cancellationToken = default)
    {
        if (userIds.Count is 0 or > ICollabClient.MaxDisconnectUsers)
            throw new ArgumentException($"A disconnect names 1 to {ICollabClient.MaxDisconnectUsers} users.", nameof(userIds));
        using var _ = await SendRawAsync(
            HttpMethod.Post, $"internal/documents/{documentId}/disconnect",
            new DisconnectUsersBody(userIds.Distinct().ToList(), issuedBefore.ToUnixTimeMilliseconds()), cancellationToken);
    }

    public Task<CollabRender> RenderPublicAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        RenderDocumentAsync(documentId, "public", cancellationToken);

    public Task<CollabRender> RenderReaderAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        RenderDocumentAsync(documentId, "reader", cancellationToken);

    private async Task<CollabRender> RenderDocumentAsync(Guid documentId, string view, CancellationToken cancellationToken)
    {
        var response = await SendAsync<RenderBody>(HttpMethod.Get, $"internal/documents/{documentId}/render?view={view}", null, cancellationToken);
        if (response.Render is not { Content.ValueKind: JsonValueKind.Object, RenderHash: { Length: > 0 } hash } render)
        {
            logger.LogError("The collab service sent a render this server can't read for document {DocumentId}", documentId);
            throw new CollabUnavailableException("The collab service sent a render this server can't read.");
        }
        return new CollabRender(render.Content.Clone(), hash, render.StateHash);
    }

    // ---- Comment marks and person suggestions (CONTRACTS C19.3, C20.3) ----

    public async Task<CollabCommentResult> AddCommentAsync(Guid documentId, CollabCommentAnchor anchor, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<CommentBody>(HttpMethod.Post, $"internal/documents/{documentId}/comments",
            new AddCommentBody("add", anchor.ThreadId, anchor.Start, anchor.End, anchor.Quote), cancellationToken);
        return new CollabCommentResult(response.Blocks ?? [], response.Quote ?? string.Empty, ReadProjection(response.Projection, documentId));
    }

    public async Task<Projection> RemoveCommentAsync(Guid documentId, Guid threadId, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<ProjectionBody>(
            HttpMethod.Post, $"internal/documents/{documentId}/comments", new RemoveCommentBody("remove", threadId), cancellationToken);
        return ReadProjection(response.Projection, documentId);
    }

    public async Task RegisterSuggestionAsync(Guid documentId, Guid suggestionId, Guid userId, CancellationToken cancellationToken = default)
    {
        using var _ = await SendRawAsync(HttpMethod.Post, $"internal/documents/{documentId}/suggestions/register",
            new RegisterSuggestionBody(suggestionId, userId), cancellationToken);
    }

    // ---- DOCX import and export (CONTRACTS C7, C24) ----

    public async Task<CollabDocxImport> ImportDocxAsync(byte[] content, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<DocxImportBody>(HttpMethod.Post, "internal/import", new DocxImportRequestBody("docx", content), cancellationToken);
        if (response.Json.ValueKind != JsonValueKind.Object)
            throw new CollabUnavailableException("The collab service sent an import this server can't read.");
        return new CollabDocxImport(
            response.Json.Clone(),
            (response.Images ?? []).Select(i => new CollabImportedImage(i.Ref ?? string.Empty, i.ContentType ?? string.Empty, i.Data ?? [])).ToList(),
            response.Warnings ?? []);
    }

    public async Task<byte[]> ExportDocxAsync(Guid documentId, IReadOnlyDictionary<Guid, CollabExportImage> images, CancellationToken cancellationToken = default)
    {
        using var response = await SendRawAsync(HttpMethod.Post, $"internal/documents/{documentId}/export",
            new DocxExportRequestBody("docx", images.ToDictionary(i => i.Key.ToString("D"), i => new DocxImageBody(null, i.Value.ContentType, i.Value.Data))),
            cancellationToken);
        return await ReadBodyAsync(response, cancellationToken);
    }

    // ---- Transclusion (CONTRACTS C42.2, C42.3) ----

    public async Task<CollabSectionRender> RenderSectionAsync(
        Guid documentId, CollabRenderView view, Guid sectionId, CancellationToken cancellationToken = default)
    {
        var name = view == CollabRenderView.Public ? "public" : "reader";
        var response = await SendAsync<RenderBody>(
            HttpMethod.Get, $"internal/documents/{documentId}/render?view={name}&section={sectionId:D}", null, cancellationToken);
        if (response.Render is not { Content.ValueKind: JsonValueKind.Array, RenderHash: { Length: > 0 } hash } render)
        {
            logger.LogError("The collab service sent a section render this server can't read for document {DocumentId}", documentId);
            throw new CollabUnavailableException("The collab service sent a render this server can't read.");
        }
        return new CollabSectionRender(render.Content.Clone(), hash, render.StateHash);
    }

    public async Task<CollabFile> ExportWithEmbedsAsync(Guid documentId, CollabExportRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await SendRawAsync(HttpMethod.Post, $"internal/documents/{documentId}/export", ExportBody(request), cancellationToken);
        var content = await ReadBodyAsync(response, cancellationToken);
        return new CollabFile(
            content,
            response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream",
            response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName);
    }

    /// <summary>
    /// The posted export's body (C42.3): <c>format</c>; <c>images</c> for docx and <c>fileUrl</c> for html only; and
    /// <c>embeds</c>, each entry exactly one of <c>{content: [blocks]}</c> or <c>{unavailable: true}</c>.
    /// </summary>
    internal static JsonObject ExportBody(CollabExportRequest request)
    {
        var body = new JsonObject
        {
            ["format"] = request.Format switch
            {
                CollabFormat.Docx => "docx",
                CollabFormat.Html => "html",
                _ => "md"
            }
        };
        if (request.Format == CollabFormat.Docx)
        {
            var images = new JsonObject();
            foreach (var (id, image) in request.Images ?? new Dictionary<Guid, CollabExportImage>())
                images[id.ToString("D")] = new JsonObject { ["contentType"] = image.ContentType, ["data"] = Convert.ToBase64String(image.Data) };
            body["images"] = images;
        }
        if (request.Format == CollabFormat.Html && !string.IsNullOrEmpty(request.FileUrl))
            body["fileUrl"] = request.FileUrl;
        var embeds = new JsonObject();
        foreach (var (sectionId, embed) in request.Embeds)
            embeds[sectionId.ToString("D")] = embed.Content is { } content
                ? new JsonObject { ["content"] = JsonNode.Parse(content.GetRawText(), null, new JsonDocumentOptions { MaxDepth = MaxJsonDepth }) }
                : new JsonObject { ["unavailable"] = true };
        body["embeds"] = embeds;
        if (request.Format == CollabFormat.Markdown && request.Paths is { } paths)
        {
            static JsonObject Map(IReadOnlyDictionary<Guid, string> entries)
            {
                var map = new JsonObject();
                foreach (var (id, path) in entries)
                    map[id.ToString("D")] = path;
                return map;
            }
            body["paths"] = new JsonObject { ["files"] = Map(paths.Files), ["documents"] = Map(paths.Documents) };
        }
        return body;
    }

    private sealed record DocxImportRequestBody(string Format, byte[] Content);

    private sealed record DocxImageBody(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Ref, string? ContentType, byte[]? Data);

    private sealed record DocxImportBody(JsonElement Json, List<DocxImageBody>? Images, List<string>? Warnings);

    private sealed record DocxExportRequestBody(string Format, Dictionary<string, DocxImageBody> Images);

    private Projection ReadProjection(JsonElement element, Guid documentId)
    {
        try
        {
            return Projection.FromJson(element).LogSkipped(logger, documentId);
        }
        catch (FormatException ex)
        {
            logger.LogError("The collab service sent a projection this server can't read: {Message}", ex.Message);
            throw new CollabUnavailableException("The collab service sent a projection this server can't read.");
        }
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method, string path, object? body, CancellationToken cancellationToken, TimeSpan? sendAgainWithin = null)
    {
        using var response = await SendRawAsync(method, path, body, cancellationToken, sendAgainWithin);
        try
        {
            var bytes = await ReadBodyAsync(response, cancellationToken);
            return JsonSerializer.Deserialize<T>(bytes, Json)
                   ?? throw new JsonException("The response body was null.");
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            logger.LogError("The collab service sent an unreadable response to {Method} {Path}: {Message}", method, path, ex.Message);
            throw new CollabUnavailableException("The collab service sent a response this server can't read.");
        }
    }

    /// <summary>
    /// Sends the request and returns a successful response; maps everything else to the collab exceptions. With
    /// <paramref name="sendAgainWithin"/> (a call that is safe to repeat), a request the collab service didn't answer
    /// in time, couldn't take or answered 5xx is sent once more, if time is left: the second attempt ends by then.
    /// </summary>
    private async Task<HttpResponseMessage> SendRawAsync(
        HttpMethod method, string path, object? body, CancellationToken cancellationToken, TimeSpan? sendAgainWithin = null)
    {
        var settings = options.Value;
        if (!settings.ServiceConfigured)
            throw CollabUnavailableException.NotConfigured("Collab:Url");

        var started = Stopwatch.GetTimestamp();
        var (response, failure) = await SendOnceAsync(settings, method, path, body, null, cancellationToken);
        if (failure is not null && sendAgainWithin is { } within)
        {
            var left = within - Stopwatch.GetElapsedTime(started) - CreateRetryPause;
            if (left > TimeSpan.Zero)
            {
                logger.LogWarning("Sending {Method} {Path} to the collab service once more: {Message}", method, path, failure.Message);
                await Task.Delay(CreateRetryPause, cancellationToken);
                (response, failure) = await SendOnceAsync(settings, method, path, body, left, cancellationToken);
            }
        }
        return failure is null ? response! : throw failure;
    }

    /// <summary>
    /// One attempt, within the client's timeout (and <paramref name="limit"/>). A successful response, or the failure
    /// worth one more attempt of a call that is safe to repeat: no answer in time, the service unreachable, a 5xx
    /// answer. Other failures throw.
    /// </summary>
    private async Task<(HttpResponseMessage? Response, CollabUnavailableException? Failure)> SendOnceAsync(
        CollabOptions settings, HttpMethod method, string path, object? body, TimeSpan? limit, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseUri(settings.Url!), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.InternalSecret);
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);

        using var limited = limit is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited?.CancelAfter(limit!.Value);
        HttpResponseMessage response;
        try
        {
            // The whole body is buffered, within the client's timeout and size limit (Configure).
            response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, limited?.Token ?? cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var waited = limit is { } l && l < http.Timeout ? l : http.Timeout;
            logger.LogWarning("The collab service didn't answer {Method} {Path} within {Timeout}", method, path, waited);
            return (null, new CollabUnavailableException("The collab service didn't answer in time.") { FailedAtThis = true });
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Couldn't reach the collab service for {Method} {Path}: {Message}", method, path, ex.Message);
            return (null, new CollabUnavailableException("The collab service can't be reached."));
        }

        if (response.IsSuccessStatusCode)
            return (response, null);

        using (response)
        {
            var problem = await ReadProblemAsync(response, cancellationToken);
            var status = (int)response.StatusCode;
            var kind = problem.Type switch
            {
                "not-found" => CollabErrorKind.NotFound,
                "invalid-request" => CollabErrorKind.InvalidRequest,
                "conflict" => CollabErrorKind.Conflict,
                "already-applied" => CollabErrorKind.AlreadyApplied,
                "too-large-to-convert" => CollabErrorKind.TooLargeToConvert,
                "section-not-found" => CollabErrorKind.SectionNotFound,
                _ => response.StatusCode switch
                {
                    HttpStatusCode.NotFound => CollabErrorKind.NotFound,
                    HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => CollabErrorKind.InvalidRequest,
                    HttpStatusCode.Conflict => CollabErrorKind.Conflict,
                    HttpStatusCode.RequestEntityTooLarge => CollabErrorKind.TooLargeToConvert,
                    _ => (CollabErrorKind?)null
                }
            };

            if (status is 401 or 403)
            {
                logger.LogError("The collab service refused the internal secret ({Status}) for {Method} {Path}", status, method, path);
                throw new CollabUnavailableException("The collab service refused this server's credentials.");
            }
            if (status >= 500 || kind is null)
            {
                logger.LogWarning("The collab service answered {Status} to {Method} {Path}: {Detail}", status, method, path, problem.Detail);
                var unavailable = new CollabUnavailableException($"The collab service answered {status}.") { FailedAtThis = true };
                return status >= 500 ? (null, unavailable) : throw unavailable;
            }
            throw new CollabRequestException(kind.Value, status, problem.Detail ?? response.ReasonPhrase ?? string.Empty, problem.MaxValue, problem.ReasonValue);
        }
    }

    private static Task<byte[]> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        response.Content.ReadAsByteArrayAsync(cancellationToken);

    private static async Task<ProblemBody> ReadProblemAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await ReadBodyAsync(response, cancellationToken);
            return JsonSerializer.Deserialize<ProblemBody>(bytes, Json) ?? new ProblemBody(null, null, null, null);
        }
        catch (JsonException)
        {
            return new ProblemBody(null, null, null, null);
        }
    }

    // Relative paths resolve under the base URL's path, also when it lacks a trailing slash.
    private static Uri BaseUri(string url) => new(url.EndsWith('/') ? url : url + "/");

    private sealed record CreateBody(Guid DocumentId, CollabContent? Content, CollabCreateReason Reason);
    private sealed record NameVersionBody(
        string Reason, string Name, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? UserId);
    private sealed record RestoreRequestBody(Guid VersionId, Guid UserId);
    private sealed record ImportBody(CollabFormat Format, string Content);
    private sealed record ImportWithRefsBody(CollabFormat Format, string Content, bool Refs);
    /// <summary><c>issuedBefore</c>: milliseconds since the epoch (CONTRACTS C7).</summary>
    private sealed record WorkspaceDisconnectBody(
        Guid UserId, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? IssuedBefore);
    private sealed record DisconnectBody(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? UserId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? IssuedBefore);

    /// <summary><c>issuedBefore</c>: milliseconds since the epoch (CONTRACTS C7, C16.7).</summary>
    private sealed record DisconnectUsersBody(List<Guid> UserIds, long IssuedBefore);

    private sealed record RenderBody(RenderWire? Render);
    private sealed record RenderWire(JsonElement Content, string? RenderHash, string? StateHash);

    private sealed record AddCommentBody(string Action, Guid ThreadId, CollabTextPoint Start, CollabTextPoint End, string Quote);
    private sealed record RemoveCommentBody(string Action, Guid ThreadId);
    private sealed record RegisterSuggestionBody(Guid SuggestionId, Guid UserId);
    private sealed record CommentBody(List<string>? Blocks, string? Quote, JsonElement Projection);
    private sealed record ProjectionBody(JsonElement Projection);
    private sealed record PatchBody(
        List<int>? Applied, List<CollabPatchConflict>? Conflicts, JsonElement Projection, CollabVersionPair? Versions, List<Guid>? Superseded,
        List<List<string>?>? EditBlocks, CollabDeletion? Deletion = null);
    private sealed record ResolveBody(List<string>? RemainingBlocks, JsonElement Projection, CollabVersionPair? Versions, List<string>? ResolvedBlocks);
    private sealed record ValuesBody(int Changed);

    private sealed record UndoBody(List<string> ReopenedBlocks, JsonElement Projection);
    private sealed record RestoreBody(CollabVersionRef Version, JsonElement Projection);
    private sealed record ImportResponseBody(JsonElement Json);
    private sealed record ImportWithRefsResponseBody(JsonElement Json, IReadOnlyList<CollabImportRef>? Refs);
    private sealed record ProblemBody(string? Type, string? Detail, JsonElement? Max, JsonElement? Reason)
    {
        /// <summary><c>reason</c> when it is a string.</summary>
        public string? ReasonValue => Reason is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

        /// <summary><c>max</c> when it is a whole number.</summary>
        public long? MaxValue => Max is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var value) ? value : null;
    }
}
