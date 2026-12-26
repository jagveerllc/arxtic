namespace Arxtic.Application.GitHub;

/// <summary>The GitHub App's installation tokens (CONTRACTS C35.3).</summary>
public interface IGitHubAppTokens
{
    /// <summary>
    /// An installation token for one repository with contents:read and metadata:read, cached until 5 minutes before
    /// it expires: narrowed to <paramref name="repositoryId"/> when the connection listed it (C35.2), else to the name.
    /// Throws CredentialRejectedException when the installation is gone or doesn't include the repository.
    /// </summary>
    Task<string> ForRepositoryAsync(long installationId, string owner, string repo, long? repositoryId, CancellationToken ct);

    /// <summary>
    /// GitHub answered 401 to <paramref name="refused"/>, a token from <see cref="ForRepositoryAsync"/> (revoked before
    /// it expired): drops it from the cache, unless another check already replaced it, and returns the repository's
    /// token, minting a new one. Throws as <see cref="ForRepositoryAsync"/> does.
    /// </summary>
    Task<string> RenewAsync(long installationId, string owner, string repo, long? repositoryId, string refused, CancellationToken ct);

    /// <summary>
    /// The installation's state as GitHub has it now (<c>GET {ApiBaseUrl}/app/installations/{id}</c> with the App's JWT):
    /// <see cref="GitHubInstallationState.Gone"/> on a 404, <see cref="GitHubInstallationState.Suspended"/> while
    /// <c>suspended_at</c> is set, else <see cref="GitHubInstallationState.Active"/>. Throws on anything else, so the
    /// caller changes nothing.
    /// </summary>
    Task<GitHubInstallationState> InstallationStateAsync(long installationId, CancellationToken ct);
}

/// <summary>An installation's state at GitHub (C35.4).</summary>
public enum GitHubInstallationState { Active, Suspended, Gone }
