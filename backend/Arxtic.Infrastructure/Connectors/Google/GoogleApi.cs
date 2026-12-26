using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Google;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Google;

/// <summary>
/// Calls to Google's APIs for one project (CONTRACTS C31.3, C36): through <see cref="OutboundHttp"/>, with the project's
/// Google account that a file was picked with, from <see cref="ICredentialAccess"/> (refreshed there before it expires). A 401 asks the
/// platform to refresh once and the call is tried again; a 429, or Drive's 403 rate-limit reasons, is a
/// <see cref="SourceBusyException"/>; any other refusal is a <see cref="GoogleApiException"/> whose message never holds
/// Google's own text, a token or a query string.
/// </summary>
public sealed class GoogleApi(
    OutboundHttp http, IProjectAccountRepository projects, ICredentialAccess credentials, TimeProvider time, IOptions<GoogleOptions> options)
{
    public const string PickAgain = "This project can't open that file. Choose it in Google Drive again.";

    public GoogleOptions Options { get; } = options.Value;

    /// <summary>A session on the account the file was picked with, for this project: one that works before one that doesn't.</summary>
    public async Task<GoogleSession> SessionAsync(Guid projectId, string fileId, CancellationToken ct)
    {
        var google = ConnectorProviders.SlugOf(ConnectorType.GoogleDrive);
        var account = (await projects.ListAsync(projectId, ct))
            .Where(a => a.Provider == google && PickedFiles.Of(a).Any(f => f.Id == fileId))
            .MaxBy(a => a.Works(time.GetUtcNow())) ?? throw new SourceReadException(PickAgain);
        return new(http, credentials, await credentials.GetAsync(account, ct));
    }
}

/// <summary>What a session's calls are about, for the messages people see.</summary>
public enum GoogleTarget { File, Sheet }

/// <summary>
/// Google refused a call. <see cref="Exception.Message"/> is what a failed check records (C31.5); <see cref="Answered"/>
/// and <see cref="Reason"/> (Google's machine-readable <c>reason</c> or <c>status</c>) let callers answer otherwise.
/// </summary>
public sealed class GoogleApiException(HttpStatusCode status, string? reason, string message) : SourceReadException(message)
{
    public HttpStatusCode Answered { get; } = status;

    public string? Reason { get; } = reason;
}

public sealed class GoogleSession
{
    /// <summary>The most a metadata, listing or properties answer may hold.</summary>
    public const int MaxJsonBytes = SourceRequests.MaxBytes;

    private static readonly HashSet<string> RateLimitReasons = new(StringComparer.Ordinal)
    {
        "rateLimitExceeded", "userRateLimitExceeded", "RESOURCE_EXHAUSTED"
    };

    private readonly OutboundHttp _http;
    private readonly ICredentialAccess _credentials;
    private ConnectorCredential _credential;

    internal GoogleSession(OutboundHttp http, ICredentialAccess credentials, ConnectorCredential credential)
    {
        _http = http;
        _credentials = credentials;
        _credential = credential;
    }

    /// <summary>A GET answered with a JSON object, at most <paramref name="maxBytes"/> (<see cref="MaxJsonBytes"/>).</summary>
    public async Task<JsonElement> GetJsonAsync(string url, GoogleTarget target, CancellationToken ct, int maxBytes = MaxJsonBytes)
    {
        var body = await GetAsync(url, target, maxBytes, headers: null, ct);
        try
        {
            using var document = JsonDocument.Parse(body.Body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Said below.
        }
        throw new GoogleApiException(body.Status, null, $"{Service(url)} answered with something other than JSON.");
    }

    /// <summary>A GET's body, at most <paramref name="maxBytes"/> (larger fails the call).</summary>
    public async Task<OutboundResponse> GetAsync(
        string url, GoogleTarget target, int maxBytes, IEnumerable<KeyValuePair<string, string>>? headers, CancellationToken ct)
    {
        while (true)
        {
            var response = await _http.SendAsync(new OutboundRequest(url)
            {
                Headers = [new("Authorization", $"Bearer {_credential.AccessToken}"), new("Accept", "application/json, text/*;q=0.9, */*;q=0.8"), .. headers ?? []],
                Timeout = SourceRequests.ProviderTimeout,
                MaxBytes = maxBytes
            }, ct);

            if (response.Status == HttpStatusCode.Unauthorized)
            {
                _credential = await _credentials.RenewAsync(_credential, ct);
                continue;
            }
            if (response.Status == HttpStatusCode.TooManyRequests)
                throw SourceBusyException.RateLimited("Google", response.RetryAfter);

            if (response.IsSuccess)
                return response;

            var reason = Reason(response);
            if (response.Status == HttpStatusCode.Forbidden && reason is not null && RateLimitReasons.Contains(reason))
                throw SourceBusyException.RateLimited("Google", response.RetryAfter);
            throw Refused(url, target, response.Status, reason);
        }
    }

    /// <summary>Google's machine-readable reason in an error answer (<c>error.errors[0].reason</c>, else <c>error.status</c>).</summary>
    private static string? Reason(OutboundResponse response)
    {
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            if (!document.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
                return null;
            if (error.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
                && errors.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } first
                && first.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                return Clean(reason.GetString());
            return error.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String ? Clean(status.GetString()) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A reason code as Google writes them (letters and underscores), or null.</summary>
    private static string? Clean(string? reason) =>
        reason is { Length: > 0 and <= 60 } && reason.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? reason : null;

    /// <summary>C31.5's message for a refusal: the status, what it means here, and nothing Google wrote.</summary>
    private static GoogleApiException Refused(string url, GoogleTarget target, HttpStatusCode status, string? reason)
    {
        var service = Service(url);
        var thing = target == GoogleTarget.Sheet ? "sheet" : "file";
        var code = (int)status;
        var message = (status, reason) switch
        {
            (HttpStatusCode.NotFound, _) when target == GoogleTarget.Sheet =>
                $"{service} answered 404: the spreadsheet is gone, or isn't shared with this account.",
            (HttpStatusCode.NotFound, _) => $"{service} answered 404: the {thing} is gone, or isn't shared with this account.",
            (HttpStatusCode.Forbidden, "exportSizeLimitExceeded") => "The file is too large for Google Drive to export.",
            (HttpStatusCode.Forbidden, "cannotDownloadFile") => "Google Drive answered 403: the file's owner doesn't allow downloading it.",
            (HttpStatusCode.Forbidden, _) => $"{service} answered 403: this account can't read the {thing}.",
            (HttpStatusCode.BadRequest, _) when target == GoogleTarget.Sheet => "Google Sheets can't read that sheet or range.",
            _ => $"{service} answered {code}."
        };
        return new GoogleApiException(status, reason, message);
    }

    private static string Service(string url) => url.Contains("/sheets/", StringComparison.Ordinal) || url.Contains("/v4/spreadsheets", StringComparison.Ordinal)
        ? "Google Sheets"
        : "Google Drive";
}
