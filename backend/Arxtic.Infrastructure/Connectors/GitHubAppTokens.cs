using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// <see cref="IGitHubAppTokens"/>: the App signs a JWT (RS256, <c>iat</c> a minute back for clock drift, <c>exp</c> nine
/// minutes on, <c>iss</c> the App ID) and asks <c>POST {ApiBaseUrl}/app/installations/{id}/access_tokens</c> for a token
/// narrowed to the one repository (<c>repository_ids</c> when its ID is known, else <c>repositories</c> by name), read
/// only. Tokens are cached per installation and repository until 5 minutes before
/// they expire (GitHub gives an hour), or until GitHub refuses one (<see cref="RenewAsync"/>). A singleton: the key is
/// read once.
/// </summary>
public sealed class GitHubAppTokens : IGitHubAppTokens, IDisposable
{
    /// <summary>A token is renewed this long before it expires.</summary>
    public static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    private readonly OutboundHttp _http;
    private readonly GitHubOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<GitHubAppTokens> _logger;
    private readonly Lazy<RSA> _key;
    private readonly ConcurrentDictionary<(long, string, long?), (string Token, DateTimeOffset ExpiresAt)> _cache = new();

    public GitHubAppTokens(OutboundHttp http, IOptions<GitHubOptions> options, TimeProvider time, ILogger<GitHubAppTokens> logger)
    {
        _http = http;
        _options = options.Value;
        _time = time;
        _logger = logger;
        _key = new Lazy<RSA>(() => GitHubAppKey.Load(_options.App.PrivateKey));
    }

    public async Task<string> ForRepositoryAsync(long installationId, string owner, string repo, long? repositoryId, CancellationToken ct)
    {
        if (!_options.App.Configured)
            throw new SourceReadException("The GitHub App isn't set up on this server (GitHub:App).");

        var fullName = $"{owner}/{repo}";
        var key = Key(installationId, owner, repo, repositoryId);
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(key, out var cached) && cached.ExpiresAt - RenewBefore > now)
            return cached.Token;

        var permissions = new { contents = "read", metadata = "read" };
        var body = repositoryId is { } id
            ? JsonSerializer.Serialize(new { repository_ids = new[] { id }, permissions })
            : JsonSerializer.Serialize(new { repositories = new[] { repo }, permissions });
        var response = await _http.SendAsync(
            new OutboundRequest(_options.Api($"app/installations/{installationId}/access_tokens"), HttpMethod.Post)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                Headers = [new("Authorization", $"Bearer {Jwt(now)}"), .. GitHubRequests.Headers()],
                Timeout = GitHubRequests.Timeout,
                MaxBytes = GitHubRequests.MaxBytes
            }, ct);

        switch (response.Status)
        {
            case HttpStatusCode.NotFound:
                _cache.TryRemove(key, out _);
                throw new CredentialRejectedException(ConnectorType.GitHub, "the GitHub App's installation is gone");
            case HttpStatusCode.UnprocessableEntity:
                throw new CredentialRejectedException(ConnectorType.GitHub, $"the GitHub App's installation doesn't include {fullName}");
            case HttpStatusCode.Forbidden:
                throw new CredentialRejectedException(ConnectorType.GitHub, "the GitHub App's installation is suspended");
            case HttpStatusCode.Unauthorized:
                _logger.LogWarning("GitHub refused the App's JWT: check GitHub:App:AppId and GitHub:App:PrivateKey");
                throw new SourceReadException("GitHub refused the App's key (GitHub:App:AppId, GitHub:App:PrivateKey).");
        }
        if (GitHubRequests.RateLimit(response) is { } busy)
            throw busy;
        response.EnsureSuccess();

        using var document = JsonDocument.Parse(response.Text);
        var root = document.RootElement;
        var token = root.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (string.IsNullOrEmpty(token) || !root.TryGetProperty("expires_at", out var e) || !e.TryGetDateTimeOffset(out var expiresAt))
            throw new SourceReadException("GitHub answered the App's token request in an unexpected shape.");
        // By name, the token is narrowed to a repository *name*: make sure it's this owner's. By ID, it's that repository
        // whatever it is called now; the source still reads by name, which GitHub sends on to the same repository after a
        // rename, and which the token can't read once another repository takes the name.
        if (root.TryGetProperty("repositories", out var repositories) && repositories.ValueKind == JsonValueKind.Array
            && !repositories.EnumerateArray().Any(r => repositoryId is { } wanted
                ? r.TryGetProperty("id", out var listed) && listed.TryGetInt64(out var value) && value == wanted
                : r.TryGetProperty("full_name", out var name) && name.ValueKind == JsonValueKind.String
                  && string.Equals(name.GetString(), fullName, StringComparison.OrdinalIgnoreCase)))
            throw new CredentialRejectedException(ConnectorType.GitHub, $"the GitHub App's installation doesn't include {fullName}");

        _cache[key] = (token, expiresAt);
        return token;
    }

    public Task<string> RenewAsync(long installationId, string owner, string repo, long? repositoryId, string refused, CancellationToken ct)
    {
        var key = Key(installationId, owner, repo, repositoryId);
        // Only the refused token: another check may already have put a new one in its place.
        if (_cache.TryGetValue(key, out var cached) && string.Equals(cached.Token, refused, StringComparison.Ordinal)
            && _cache.TryRemove(new KeyValuePair<(long, string, long?), (string, DateTimeOffset)>(key, cached)))
            _logger.LogInformation("GitHub refused installation {InstallationId}'s cached token; minting another", installationId);
        return ForRepositoryAsync(installationId, owner, repo, repositoryId, ct);
    }

    public async Task<GitHubInstallationState> InstallationStateAsync(long installationId, CancellationToken ct)
    {
        if (!_options.App.Configured)
            throw new SourceReadException("The GitHub App isn't set up on this server (GitHub:App).");

        var response = await _http.SendAsync(
            new OutboundRequest(_options.Api($"app/installations/{installationId}"))
            {
                Headers = [new("Authorization", $"Bearer {Jwt(_time.GetUtcNow())}"), .. GitHubRequests.Headers()],
                Timeout = GitHubRequests.Timeout,
                MaxBytes = GitHubRequests.MaxBytes
            }, ct);
        if (response.Status == HttpStatusCode.NotFound)
            return GitHubInstallationState.Gone;
        if (response.Status == HttpStatusCode.Unauthorized)
        {
            _logger.LogWarning("GitHub refused the App's JWT: check GitHub:App:AppId and GitHub:App:PrivateKey");
            throw new SourceReadException("GitHub refused the App's key (GitHub:App:AppId, GitHub:App:PrivateKey).");
        }
        response.EnsureSuccess();

        using var document = JsonDocument.Parse(response.Text);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var id) || !id.TryGetInt64(out var value) || value != installationId)
            throw new SourceReadException("GitHub answered the installation request in an unexpected shape.");
        return root.TryGetProperty("suspended_at", out var suspended) && suspended.ValueKind == JsonValueKind.String
            ? GitHubInstallationState.Suspended
            : GitHubInstallationState.Active;
    }

    private static (long, string, long?) Key(long installationId, string owner, string repo, long? repositoryId) =>
        (installationId, $"{owner}/{repo}".ToLowerInvariant(), repositoryId);

    /// <summary>The App's JWT (C35.3), signed with <c>System.Security.Cryptography</c>.</summary>
    internal string Jwt(DateTimeOffset now)
    {
        var header = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iat = now.AddSeconds(-60).ToUnixTimeSeconds(),
            exp = now.AddMinutes(9).ToUnixTimeSeconds(),
            iss = long.Parse(_options.App.AppId)
        }));
        var signature = _key.Value.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{header}.{payload}.{Base64Url.EncodeToString(signature)}";
    }


    public void Dispose()
    {
        if (_key.IsValueCreated)
            _key.Value.Dispose();
    }
}

/// <summary>What every GitHub request shares (C35.3): headers, 30 s and 16 MiB per request, and its rate limits.</summary>
internal static class GitHubRequests
{
    public static readonly TimeSpan Timeout = SourceRequests.ProviderTimeout;
    public const int MaxBytes = 16 * 1024 * 1024;
    public const string ApiVersion = "2022-11-28";

    /// <summary>Headers for every hop: <c>Accept</c>, the API version and a user agent. Never credentials.</summary>
    public static List<KeyValuePair<string, string>> Headers(string accept = "application/vnd.github+json") =>
    [
        new("Accept", accept),
        new("X-GitHub-Api-Version", ApiVersion),
        new("User-Agent", "Arxtic")
    ];

    /// <summary>
    /// A rate limit as a Busy check (C31.3): a 429, or a 403 with <c>Retry-After</c> or no requests left
    /// (<c>x-ratelimit-remaining: 0</c>, waiting until <c>x-ratelimit-reset</c>). Null for anything else.
    /// </summary>
    public static SourceBusyException? RateLimit(OutboundResponse response)
    {
        var limited = response.Status == HttpStatusCode.TooManyRequests
                      || (response.Status == HttpStatusCode.Forbidden
                          && (response.RetryAfter is not null || response.Header("x-ratelimit-remaining") == "0"));
        if (!limited)
            return null;
        var retryAfter = response.RetryAfter;
        if (retryAfter is null && long.TryParse(response.Header("x-ratelimit-reset"), out var reset))
            retryAfter = DateTimeOffset.FromUnixTimeSeconds(reset) - DateTimeOffset.UtcNow;
        return SourceBusyException.RateLimited("GitHub", retryAfter);
    }
}
