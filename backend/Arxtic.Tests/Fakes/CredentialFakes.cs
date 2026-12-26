using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Google;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arxtic.Tests.Fakes;

// Fakes for the accounts of CONTRACTS C33. Connectors under test read theirs from FakeCredentialAccess; routes and sign-ins
// store through FakeOutsideAccounts; sign-ins talk to FakeOAuthProvider. The shared package tests the real store.

/// <summary>The app's secret, for tests that encrypt and decrypt.</summary>
public static class TestCredentials
{
    public const string Secret = "test-signing-secret-0123456789abcdef-0123456789";
    public const string OtherSecret = "another-signing-secret-0123456789abcdef-012345";

    public static AppSecret App(string secret = Secret, params string[] previous) =>
        new(Options.Create(new AppSecretOptions { SigningSecret = secret, PreviousSigningSecrets = previous }));

    /// <summary>The source with the secrets of its settings encrypted, as they are stored.</summary>
    public static Source Sealed(this Source source)
    {
        source.UpdateConnectionConfig(App().SealSettings(source, source.ConnectionConfig));
        return source;
    }

    /// <summary>Puts the accounts in memory in place of the database's.</summary>
    public static IServiceCollection AddFakeAccounts(this IServiceCollection services, FakeOutsideAccounts accounts) =>
        services.AddSingleton<IOutsideAccounts>(accounts).AddSingleton<IProjectAccountRepository>(accounts);

    /// <summary>An empty JSON object, or <paramref name="json"/> parsed.</summary>
    public static JsonElement Json(string json = "{}") => JsonSerializer.Deserialize<JsonElement>(json);
}

/// <summary>Credentials by project and provider, each a value or an exception to throw.</summary>
public sealed class FakeCredentialAccess : ICredentialAccess
{
    private readonly Dictionary<(Guid ProjectId, ConnectorType Provider), Func<ConnectorCredential>> _credentials = new();

    /// <summary>Every credential a connector said was refused, in order.</summary>
    public List<ConnectorCredential> Refused { get; } = [];

    public int Gets { get; private set; }

    /// <summary>The token that a renewal gives. Without one (the default) the account has to be connected again.</summary>
    public string? Renewed { get; set; }

    public FakeCredentialAccess With(
        Guid projectId, ConnectorType provider, string? accessToken, CredentialKind kind = CredentialKind.Token,
        string accountId = "account-1", string metadata = "{}")
    {
        var id = Guid.NewGuid();
        var credential = new ConnectorCredential(id, provider, kind, accessToken is null ? null : new OutsideToken(id, accessToken), accountId,
            TestCredentials.Json(metadata));
        _credentials[(projectId, provider)] = () => credential;
        return this;
    }

    public FakeCredentialAccess Throws(Guid projectId, ConnectorType provider, Exception exception)
    {
        _credentials[(projectId, provider)] = () => throw exception;
        return this;
    }

    public Task<ConnectorCredential> GetAsync(Guid projectId, ConnectorType provider, CancellationToken ct)
    {
        Gets++;
        return _credentials.TryGetValue((projectId, provider), out var get)
            ? Task.FromResult(get())
            : throw new CredentialMissingException(provider);
    }

    public Task<ConnectorCredential> GetAsync(OutsideAccount account, CancellationToken ct)
    {
        ConnectorProviders.TryParse(account.Provider, out var provider);
        return GetAsync(account.OwnerId, provider, ct);
    }

    public Task<ConnectorCredential> RenewAsync(ConnectorCredential refused, CancellationToken ct)
    {
        Refused.Add(refused);
        // As the real one: a new token that is refused right away won't get better by asking again.
        return Renewed is { } token && refused.AccessToken != token
            ? Task.FromResult(refused with { Token = new OutsideToken(refused.Id, token) })
            : throw new ConnectAgainException($"{refused.Provider} account");
    }
}

/// <summary>Accounts in memory, with what each was connected with (<see cref="Connected"/>) in the clear.</summary>
public sealed class FakeOutsideAccounts : IOutsideAccounts, IProjectAccountRepository
{
    public List<OutsideAccount> Accounts { get; } = [];

    /// <summary>What each account was last connected with, by its id.</summary>
    public Dictionary<Guid, NewOutsideAccount> Connected { get; } = new();

    public DateTimeOffset Now { get; set; } = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Adds an account as if someone had connected it before.</summary>
    public OutsideAccount Add(Guid projectId, ConnectorType provider, string externalId = "account-1", string name = "Test account",
        string? details = null, bool signedIn = false, Guid? connectedBy = null, DateTimeOffset? refusedAt = null)
    {
        var account = Store(new NewOutsideAccount(projectId, ConnectorProviders.SlugOf(provider)!, new OutsideProfile(externalId, name, details),
            connectedBy ?? Guid.NewGuid()) { Tokens = signedIn ? new OAuthTokens("access-1", "refresh-1") : null });
        account.RefusedAt = refusedAt;
        return account;
    }

    public Task<OutsideAccount> ConnectAsync(NewOutsideAccount account, CancellationToken ct) => Task.FromResult(Store(account));

    public Task<OutsideToken> TokenAsync(Guid accountId, CancellationToken ct)
    {
        var account = Accounts.SingleOrDefault(a => a.Id == accountId);
        return account is { RefusedAt: null } && (Connected[accountId].Tokens?.AccessToken ?? Connected[accountId].Key) is { } token
            ? Task.FromResult(new OutsideToken(accountId, token))
            : throw new ConnectAgainException(account?.Name);
    }

    public Task<OutsideToken> RenewAsync(OutsideToken refused, CancellationToken ct)
    {
        var account = Accounts.Single(a => a.Id == refused.AccountId);
        account.RefusedAt = Now;
        throw new ConnectAgainException(account.Name);
    }

    public Task RemoveAsync(Guid accountId, CancellationToken ct)
    {
        Accounts.RemoveAll(a => a.Id == accountId);
        return Task.CompletedTask;
    }

    public Task<OutsideAccount?> FindAsync(Guid projectId, ConnectorType provider, CancellationToken ct) =>
        Task.FromResult(Accounts.SingleOrDefault(a => a.OwnerId == projectId && a.Provider == ConnectorProviders.SlugOf(provider)));

    public Task<IReadOnlyList<OutsideAccount>> ListAsync(Guid projectId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OutsideAccount>>([.. Accounts.Where(a => a.OwnerId == projectId)]);

    public Task<IReadOnlyList<OutsideAccount>> ListByAccountAsync(ConnectorType provider, string externalId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OutsideAccount>>(
            [.. Accounts.Where(a => a.Provider == ConnectorProviders.SlugOf(provider) && a.ExternalId == externalId)]);

    public Task SetRefusedAsync(IReadOnlyCollection<Guid> ids, DateTimeOffset? at, CancellationToken ct)
    {
        foreach (var account in Accounts.Where(a => ids.Contains(a.Id)))
            account.RefusedAt = at;
        return Task.CompletedTask;
    }

    private OutsideAccount Store(NewOutsideAccount connected)
    {
        var account = Accounts.SingleOrDefault(a => a.OwnerId == connected.OwnerId && a.Provider == connected.Provider &&
            (a.ExternalId == connected.Profile.Id || a.Id == connected.Replaces));
        if (account is null)
            Accounts.Add(account = new OutsideAccount { OwnerId = connected.OwnerId, Provider = connected.Provider });
        Set(nameof(OutsideAccount.ExternalId), connected.Profile.Id);
        Set(nameof(OutsideAccount.Name), connected.Profile.Name);
        Set(nameof(OutsideAccount.Details), connected.Profile.Details);
        Set(nameof(OutsideAccount.SignedIn), connected.Tokens is not null);
        Set(nameof(OutsideAccount.ConnectedBy), connected.ConnectedBy);
        Set(nameof(OutsideAccount.ConnectedAt), Now);
        account.RefusedAt = null;
        Connected[account.Id] = connected;
        return account;

        // Only the package may write these, so that nothing in the app changes an account behind its back.
        void Set(string property, object? value) => typeof(OutsideAccount).GetProperty(property)!.SetValue(account, value);
    }
}

/// <summary>A service that answers from its properties and records what it was asked. A picked file's name is its ID.</summary>
public sealed class FakeOAuthProvider(string id = "google") : OAuthProvider(null!, TimeProvider.System), IFilePicker
{
    public override string Id => id;
    public override string Name => "Fake";
    public string? Client { get; set; } = "client-id";
    protected override string? ClientId => Client;
    protected override string? ClientSecret => "client-secret";
    protected override string AuthorizeUrl => "https://provider.example/authorize";
    protected override string TokenUrl => "https://provider.example/token";

    public OAuthTokens Tokens { get; set; } = new("access-1", "refresh-1", DateTimeOffset.UtcNow.AddHours(1), "read");

    public OutsideProfile Account { get; set; } = new("account-1", "Test account");

    /// <summary>Thrown by the next exchanges instead of answering.</summary>
    public Exception? ExchangeFailure { get; set; }

    public List<(string Code, string Callback, string Verifier)> Exchanges { get; } = [];

    /// <summary>What was given back, by its refresh token.</summary>
    public List<string?> Revocations { get; } = [];

    public override Task<OutsideProfile> DescribeAsync(OAuthTokens tokens, CancellationToken ct) => Task.FromResult(Account);

    public Task<IReadOnlyList<PickedFile>> PickedAsync(string? ids, OAuthTokens tokens, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PickedFile>>([.. (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(file => new PickedFile(file, file, "text/plain", Clock.GetUtcNow()))]);

    public override Task<OAuthTokens> ExchangeAsync(string code, string callback, string verifier, CancellationToken ct)
    {
        Exchanges.Add((code, callback, verifier));
        return ExchangeFailure is { } failure ? Task.FromException<OAuthTokens>(failure) : Task.FromResult(Tokens);
    }

    public override Task RevokeAsync(OAuthTokens tokens, CancellationToken ct)
    {
        Revocations.Add(tokens.RefreshToken);
        return Task.CompletedTask;
    }
}

/// <summary>Checks a pasted token: accepts any but <see cref="Refused"/>, and records what it was given.</summary>
public sealed class FakeTokenChecker(ConnectorType provider = ConnectorType.Notion) : ITokenCredentialChecker
{
    public ConnectorType Provider { get; } = provider;

    /// <summary>A token the provider refuses (CredentialRejectedException, as a 401 would).</summary>
    public string Refused { get; set; } = "refused-token";

    public OutsideProfile Account { get; set; } = new("workspace-1", "Acme wiki", """{"workspaceName":"Acme"}""");

    public List<(string Token, string Metadata)> Checks { get; } = [];

    public Task<OutsideProfile> CheckAsync(string token, JsonElement metadata, CancellationToken ct)
    {
        Checks.Add((token, metadata.GetRawText()));
        return token == Refused
            ? throw new CredentialRejectedException(Provider, "the token was refused")
            : Task.FromResult(Account);
    }
}
