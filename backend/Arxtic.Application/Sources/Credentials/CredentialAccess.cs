using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.OutsideAccounts;

namespace Arxtic.Application.Sources.Credentials;

/// <summary>What connectors read a project's account through (CONTRACTS C33.3), never their <c>connectionConfig</c>.</summary>
public interface ICredentialAccess
{
    /// <summary>
    /// The project's account at the service, with a token that works now. <see cref="CredentialMissingException"/> without
    /// one, <see cref="ConnectAgainException"/> when someone has to connect it again.
    /// </summary>
    Task<ConnectorCredential> GetAsync(Guid projectId, ConnectorType provider, CancellationToken ct);

    /// <summary>The same for one of the project's accounts, when it has several at the service (Google).</summary>
    Task<ConnectorCredential> GetAsync(OutsideAccount account, CancellationToken ct);

    /// <summary>
    /// The service answered 401 to <paramref name="refused"/>. Gives it another token to try. When there is none, or the
    /// service refused that one too, it's <see cref="ConnectAgainException"/>, and people see that the account needs them.
    /// </summary>
    Task<ConnectorCredential> RenewAsync(ConnectorCredential refused, CancellationToken ct);
}

/// <inheritdoc cref="ICredentialAccess"/>
public sealed class CredentialAccess(IProjectAccountRepository projects, IOutsideAccounts accounts) : ICredentialAccess
{
    public async Task<ConnectorCredential> GetAsync(Guid projectId, ConnectorType provider, CancellationToken ct) =>
        await GetAsync(await projects.FindAsync(projectId, provider, ct) ?? throw new CredentialMissingException(provider), ct);

    public async Task<ConnectorCredential> GetAsync(OutsideAccount account, CancellationToken ct)
    {
        ConnectorProviders.TryParse(account.Provider, out var provider);
        var credential = new ConnectorCredential(account.Id, provider, account.Kind(), null, account.ExternalId, account.Settings());
        if (credential.Kind != CredentialKind.GitHubApp)
            return credential with { Token = await AskAsync(provider, () => accounts.TokenAsync(account.Id, ct)) };
        return account.RefusedAt is null ? credential : throw new ConnectAgainException(account.Name);
    }

    public async Task<ConnectorCredential> RenewAsync(ConnectorCredential refused, CancellationToken ct) =>
        refused with { Token = await AskAsync(refused.Provider, () => accounts.RenewAsync(refused.Token!, ct)) };

    private static async Task<OutsideToken> AskAsync(ConnectorType provider, Func<Task<OutsideToken>> ask)
    {
        try
        {
            return await ask();
        }
        catch (OAuthRefusedException ex)
        {
            throw new SourceReadException($"{ConnectorProviders.NameOf(provider)} gave no new access token. The next check tries again.", ex);
        }
    }
}

/// <summary>A project's account as a connector uses it.</summary>
/// <param name="Token">Null for the GitHub App, which mints its tokens per check.</param>
/// <param name="AccountId">The account's ID at the service.</param>
/// <param name="Settings">What is kept with the account, never a secret.</param>
public sealed record ConnectorCredential(
    Guid Id, ConnectorType Provider, CredentialKind Kind, OutsideToken? Token, string AccountId, JsonElement Settings)
{
    public string AccessToken => Token?.Value ?? "";

    /// <summary>Without the token, so logging a credential never writes it.</summary>
    public override string ToString() => $"ConnectorCredential {{ Id = {Id}, Provider = {Provider}, Kind = {Kind}, AccountId = {AccountId} }}";
}

/// <summary>Checks a pasted token with one call to the service (CONTRACTS C33.3).</summary>
public interface ITokenCredentialChecker
{
    ConnectorType Provider { get; }

    /// <summary>The account the token belongs to. Throws <see cref="CredentialRejectedException"/> when the service refuses it.</summary>
    Task<OutsideProfile> CheckAsync(string token, JsonElement metadata, CancellationToken ct);
}
