using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Application.Connectors;
using Arxtic.Application.Google;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Sources.Credentials;

/// <summary>
/// The accounts at other services that projects read their sources through (CONTRACTS C33), one per service, and of Google
/// one for each person who picked files. The rows are the shared packages' <see cref="OutsideAccount"/>, owned by the project; <see cref="IOutsideAccounts"/> writes them and
/// is the only one that reads their tokens.
/// </summary>
public interface IProjectAccountRepository
{
    Task<OutsideAccount?> FindAsync(Guid projectId, ConnectorType provider, CancellationToken ct);

    Task<IReadOnlyList<OutsideAccount>> ListAsync(Guid projectId, CancellationToken ct);

    /// <summary>Every project's row for one account at the service (app hooks: a GitHub installation, a Slack team).</summary>
    Task<IReadOnlyList<OutsideAccount>> ListByAccountAsync(ConnectorType provider, string externalId, CancellationToken ct);

    /// <summary>What the service itself said about these accounts: refused since <paramref name="at"/>, or null when they work.</summary>
    Task SetRefusedAsync(IReadOnlyCollection<Guid> ids, DateTimeOffset? at, CancellationToken ct);
}

/// <summary>Connects an account to a project, whichever way it came: a sign-in, a pasted token or the GitHub App.</summary>
public sealed class ProjectAccounts(
    IProjectAccountRepository projects, ISourceRepository sources, IOutsideAccounts accounts, IWorkspaceActivityLog activity, ILogger<ProjectAccounts> logger)
{
    /// <summary>
    /// It takes the place of the account the project had for the service, except Google's, which are one for each person who
    /// picked files. The caller has checked that the person may edit the project.
    /// </summary>
    /// <param name="tokens">What a sign-in gave.</param>
    /// <param name="key">What the person pasted. Neither for the GitHub App, which mints its tokens per check.</param>
    /// <param name="picked">The files the person picked, which join those picked with this account before.</param>
    public async Task<OutsideAccount> ConnectAsync(ProjectMembership membership, User user, ConnectorType provider, OutsideProfile profile,
        CancellationToken ct, OAuthTokens? tokens = null, string? key = null, IReadOnlyList<PickedFile>? picked = null)
    {
        var projectId = membership.Project.Id;
        OutsideAccount? held = null;
        if (picked is null)
            held = await projects.FindAsync(projectId, provider, ct);
        else
        {
            var before = (await projects.ListAsync(projectId, ct)).FirstOrDefault(a => a.Provider == ConnectorProviders.SlugOf(provider) && a.ExternalId == profile.Id);
            var read = (await sources.ListByProjectAsync(projectId, ct)).Select(s => s.ConnectionConfig ?? string.Empty).ToList();
            profile = profile with { Details = PickedFiles.Add(before, picked, id => read.Any(config => config.Contains(id, StringComparison.Ordinal))) };
        }
        var account = await accounts.ConnectAsync(new NewOutsideAccount(projectId, ConnectorProviders.SlugOf(provider)!, profile, user.Id)
        {
            Tokens = tokens, Key = key, Replaces = held?.Id
        }, ct);
        logger.LogInformation("{Provider} account {AccountId} connected to project {ProjectId} by {UserId}", provider, account.Id, projectId, user.Id);
        await activity.RecordAsync(new ActivityEntry(membership.Workspace.Id, WorkspaceActions.AccountConnected, user.Id)
        {
            Target = ActivityTarget.Of(membership.Project), Subject = account.Provider, To = account.Name
        }, ct);
        return account;
    }
}

public static class ProjectAccountExtensions
{
    public static CredentialKind Kind(this OutsideAccount account) =>
        account.SignedIn ? CredentialKind.OAuth
        : account.Provider == ConnectorProviders.SlugOf(ConnectorType.GitHub) ? CredentialKind.GitHubApp
        : CredentialKind.Token;

    /// <summary>The settings kept with the account, never a secret: Jira's site, GitHub's repositories.</summary>
    public static JsonElement Settings(this OutsideAccount account) => JsonSerializer.Deserialize<JsonElement>(account.Details ?? "{}");
}
