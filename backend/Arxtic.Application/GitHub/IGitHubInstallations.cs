namespace Arxtic.Application.GitHub;

/// <summary>
/// An installation of the App, as the installing person's own lists show it: the installation's account, and the
/// repositories of the installation that this person can read (<c>full_name</c>s, lower case), at most
/// <see cref="IGitHubInstallations.MaxRepositories"/>, and each one's GitHub ID by that name (<see cref="RepositoryIds"/>).
/// </summary>
public sealed record GitHubInstallation(
    long Id, string AccountLogin, string AccountType, string RepositorySelection, string UserLogin, IReadOnlyList<string> Repositories,
    IReadOnlyDictionary<string, long>? RepositoryIds = null);

/// <summary>Checks, when the App is installed, that the installation is the installing person's (C35.2 step 4).</summary>
public interface IGitHubInstallations
{
    /// <summary>The most repositories recorded for one connection (10 pages of 100); any others are refused.</summary>
    public const int MaxRepositories = 1000;

    /// <summary>
    /// Exchanges the person's <paramref name="code"/> for their user token at <c>{OAuthBaseUrl}/login/oauth/access_token</c>,
    /// reads their login (<c>GET {ApiBaseUrl}/user</c>), looks for <paramref name="installationId"/> in
    /// <c>{ApiBaseUrl}/user/installations</c> (up to 10 pages of 100), then lists the repositories of that installation
    /// the person can read (<c>/user/installations/{id}/repositories</c>, up to 10 pages of 100). Null when the
    /// installation isn't theirs. The user token is never kept. Throws <see cref="GitHubCodeExchangeException"/> when
    /// GitHub refuses the code.
    /// </summary>
    Task<GitHubInstallation?> FindUsersInstallationAsync(string code, long installationId, CancellationToken ct);
}

/// <summary>GitHub refused the installing person's code: the setup ends with <c>reason=token_exchange_failed</c>.</summary>
public sealed class GitHubCodeExchangeException(string message) : Exception(message);
