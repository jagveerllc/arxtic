using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.GitHub;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// <see cref="IGitHubInstallations"/> through the outbound guard: GitHub's OAuth token exchange for the App's user
/// authorization, then, with that user token, the person's login (<c>GET /user</c>), their installations ("List app
/// installations accessible to the user access token") and the installation's repositories they can read ("List
/// repositories accessible to the user access token").
/// </summary>
public sealed class GitHubInstallations(OutboundHttp http, IOptions<GitHubOptions> options) : IGitHubInstallations
{
    public const int PageSize = 100;
    public const int MaxPages = 10;

    public async Task<GitHubInstallation?> FindUsersInstallationAsync(string code, long installationId, CancellationToken ct)
    {
        var github = options.Value;
        var userToken = await ExchangeAsync(github, code, ct);

        string login;
        using (var user = await GetAsync(github, userToken, "user", ct))
            login = Text(user.RootElement, "login") is { Length: > 0 and <= 100 } name
                ? name
                : throw new SourceReadException("GitHub answered /user in an unexpected shape.");

        for (var page = 1; page <= MaxPages; page++)
        {
            using var document = await GetAsync(github, userToken, $"user/installations?per_page={PageSize}&page={page}", ct);
            var installations = List(document.RootElement, "installations");
            foreach (var installation in installations.EnumerateArray())
            {
                if (installation.ValueKind != JsonValueKind.Object)
                    continue;
                if (!installation.TryGetProperty("id", out var id) || !id.TryGetInt64(out var value) || value != installationId)
                    continue;
                var account = installation.TryGetProperty("account", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
                var repositories = await RepositoriesAsync(github, userToken, installationId, ct);
                return new GitHubInstallation(
                    value,
                    Text(account, "login") ?? "",
                    Text(account, "type") ?? "",
                    Text(installation, "repository_selection") ?? "",
                    login,
                    repositories.Select(r => r.FullName).ToList(),
                    repositories.Where(r => r.Id is not null).ToDictionary(r => r.FullName, r => r.Id!.Value, StringComparer.Ordinal));
            }
            if (installations.GetArrayLength() < PageSize)
                break;
        }
        return null;
    }

    /// <summary>
    /// The installation's repositories the person can read, lower case, with their IDs, at most
    /// <see cref="IGitHubInstallations.MaxRepositories"/>: any beyond that are left out, so a source on one is refused.
    /// </summary>
    private async Task<List<(string FullName, long? Id)>> RepositoriesAsync(
        GitHubOptions github, string userToken, long installationId, CancellationToken ct)
    {
        var found = new List<(string FullName, long? Id)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= MaxPages && found.Count < IGitHubInstallations.MaxRepositories; page++)
        {
            using var document = await GetAsync(github, userToken,
                $"user/installations/{installationId}/repositories?per_page={PageSize}&page={page}", ct);
            var repositories = List(document.RootElement, "repositories");
            foreach (var repository in repositories.EnumerateArray())
                if (Text(repository, "full_name") is { Length: > 2 and <= 201 } fullName && found.Count < IGitHubInstallations.MaxRepositories
                    && seen.Add(fullName.ToLowerInvariant()))
                    found.Add((fullName.ToLowerInvariant(),
                        repository.TryGetProperty("id", out var id) && id.TryGetInt64(out var value) && value > 0 ? value : null));
            if (repositories.GetArrayLength() < PageSize)
                break;
        }
        return found;
    }

    /// <summary>A GET with the person's user token. A rate limit fails the setup as a refused exchange does.</summary>
    private async Task<JsonDocument> GetAsync(GitHubOptions github, string userToken, string path, CancellationToken ct)
    {
        var response = await http.SendAsync(
            new OutboundRequest(github.Api(path))
            {
                Headers = [new("Authorization", $"Bearer {userToken}"), .. GitHubRequests.Headers()],
                Timeout = GitHubRequests.Timeout,
                MaxBytes = GitHubRequests.MaxBytes
            }, ct);
        if (GitHubRequests.RateLimit(response) is { } busy)
            throw new GitHubCodeExchangeException(busy.Message);
        response.EnsureSuccess();
        return JsonDocument.Parse(response.Text);
    }

    private static JsonElement List(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list
            : throw new SourceReadException($"GitHub listed the {name} in an unexpected shape.");

    /// <summary>The person's user token for the code GitHub sent with the setup.</summary>
    private async Task<string> ExchangeAsync(GitHubOptions github, string code, CancellationToken ct)
    {
        var response = await http.SendAsync(
            new OutboundRequest(github.OAuth("login/oauth/access_token"), HttpMethod.Post)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = github.App.ClientId,
                    ["client_secret"] = github.App.ClientSecret,
                    ["code"] = code
                }),
                Headers = GitHubRequests.Headers("application/json"),
                Timeout = GitHubRequests.Timeout
            }, ct);
        if (!response.IsSuccess)
            throw new GitHubCodeExchangeException($"GitHub answered the code exchange with {(int)response.Status}.");
        using var document = JsonDocument.Parse(response.Text);
        // GitHub answers a refused code with 200 and an "error" member, never echoed: it may say why the code failed.
        return Text(document.RootElement, "access_token") is { Length: > 0 } token
            ? token
            : throw new GitHubCodeExchangeException("GitHub didn't exchange the code.");
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
