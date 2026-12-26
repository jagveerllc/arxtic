using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Notion;

/// <summary>Why Notion refused a call.</summary>
public enum NotionRefusal { Unauthorized, Forbidden, NotFound, RateLimited, Invalid, Other }

/// <summary>
/// Notion refused a call. <see cref="Exception.Message"/> names only the status and Notion's machine-readable
/// <c>code</c>, never its own text; a connector puts what it means for the source in its own message (C31.5).
/// </summary>
public sealed class NotionApiException(NotionRefusal refusal, int status, string? code, TimeSpan? retryAfter = null)
    : SourceReadException(code is null ? $"Notion answered {status}." : $"Notion answered {status} ({code}).")
{
    public NotionRefusal Refusal { get; } = refusal;

    /// <summary>Notion's own error code.</summary>
    public string? Error { get; } = code;

    public TimeSpan? Wait { get; } = retryAfter;
}

/// <summary>
/// Notion's REST API (CONTRACTS C37) through <see cref="OutboundHttp"/>: <c>{ApiBaseUrl}/v1/…</c> with the token as
/// <c>Bearer</c> (first hop only), <c>Notion-Version: {Sources:Notion:Version}</c>, 30 s and 1.5 MB per request, and
/// <see cref="INotionPacer"/>'s pace per credential. A refusal throws a <see cref="NotionApiException"/> that says which
/// (401, 403, 404, 429 with <c>Retry-After</c>, a 400 <c>validation_error</c>); an answer that isn't a JSON object
/// fails plainly.
/// </summary>
public sealed partial class NotionApi(OutboundHttp http, INotionPacer pacer, IOptions<NotionOptions> options)
{
    /// <summary>The most one answer may hold.</summary>
    public const int MaxResponseBytes = SourceRequests.MaxBytes;

    private static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = 64 };

    [GeneratedRegex("^[a-z][a-z_]{0,59}$", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorCode();

    public NotionOptions Options { get; } = options.Value;

    /// <summary><c>GET /v1/{path}</c>; <paramref name="path"/> is already escaped.</summary>
    public Task<JsonElement> GetAsync(string token, string paceKey, string path, CancellationToken ct) =>
        SendAsync(token, paceKey, HttpMethod.Get, path, body: null, ct);

    /// <summary><c>POST /v1/{path}</c> with a JSON body.</summary>
    public Task<JsonElement> PostAsync(string token, string paceKey, string path, JsonNode body, CancellationToken ct) =>
        SendAsync(token, paceKey, HttpMethod.Post, path, body, ct);

    /// <summary>
    /// The workspace behind <paramref name="token"/> (<c>GET /v1/users/me</c>, the bot user): its ID as the account, and
    /// "Notion (workspace)" as the label. The bot's owner, which may carry a person's email address, is never read.
    /// </summary>
    public async Task<OutsideProfile> DescribeAsync(string token, string paceKey, CancellationToken ct)
    {
        var me = await GetAsync(token, paceKey, "users/me", ct);
        var bot = me.TryGetProperty("bot", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
        var workspaceId = String(bot, "workspace_id")?.Trim();
        if (string.IsNullOrEmpty(workspaceId) || workspaceId.Length > 200)
            throw new SourceReadException("Notion's answer names no workspace for this token: is it an integration's token?");
        var name = OneLine(String(bot, "workspace_name"));
        name = string.IsNullOrEmpty(name) ? null : TextCut.Prefix(name, 100).TrimEnd();
        return name is null
            ? new OutsideProfile(workspaceId, "Notion")
            : new OutsideProfile(workspaceId, $"Notion ({name})", JsonSerializer.Serialize(new { workspaceName = name }));
    }

    /// <summary>The pace key for a token that has no credential yet (a pasted token's check): a hash, never the token.</summary>
    public static string PaceKeyOf(string token) =>
        "token:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..16];

    private async Task<JsonElement> SendAsync(string token, string paceKey, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        await pacer.WaitAsync(paceKey, ct);
        var response = await http.SendAsync(new OutboundRequest($"{Options.Api}/v1/{path}", method)
        {
            Content = body is null ? null : new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            Headers = [new("Authorization", new AuthenticationHeaderValue("Bearer", token).ToString()), new("Notion-Version", Options.ApiVersion), new("Accept", "application/json")],
            Timeout = SourceRequests.ProviderTimeout,
            MaxBytes = MaxResponseBytes
        }, ct);

        if (response.Status == HttpStatusCode.TooManyRequests)
            throw new NotionApiException(NotionRefusal.RateLimited, 429, "rate_limited", response.RetryAfter);

        JsonElement answer = default;
        var parsed = false;
        try
        {
            using var document = JsonDocument.Parse(response.Body, ReadOptions);
            answer = document.RootElement.Clone();
            parsed = answer.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            // Judged by the status below.
        }

        if (!response.IsSuccess)
        {
            var status = (int)response.Status;
            var code = parsed && String(answer, "code") is { } given && ErrorCode().IsMatch(given) ? given : null;
            var refusal = status switch
            {
                401 => NotionRefusal.Unauthorized,
                403 => NotionRefusal.Forbidden,
                404 => NotionRefusal.NotFound,
                400 => NotionRefusal.Invalid,
                _ => NotionRefusal.Other
            };
            throw new NotionApiException(refusal, status, code, response.RetryAfter);
        }
        if (!parsed)
            throw new SourceReadException("Notion answered with something other than a JSON object.");
        return answer;
    }

    /// <summary>A string property, or null.</summary>
    internal static string? String(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>One line: control characters and line breaks become spaces, runs of spaces one.</summary>
    internal static string OneLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = builder.Length > 0;
                continue;
            }
            if (space)
                builder.Append(' ');
            space = false;
            builder.Append(c);
        }
        return builder.ToString();
    }
}
