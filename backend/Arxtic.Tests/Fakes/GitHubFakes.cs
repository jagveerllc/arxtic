using Arxtic.Application.Connectors;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Arxtic.Tests.Fakes;

/// <summary>App installation tokens: <c>ghs_app_&lt;installation&gt;</c>, or what <see cref="Answer"/> says.</summary>
public sealed class FakeGitHubAppTokens : IGitHubAppTokens
{
    public List<(long InstallationId, string Owner, string Repo)> Calls { get; } = [];

    /// <summary>The repository ID each call was narrowed to (null: by name).</summary>
    public List<long?> RepositoryIds { get; } = [];

    public Func<long, string, string, string> Answer { get; set; } = (id, _, _) => $"ghs_app_{id}";

    public Task<string> ForRepositoryAsync(long installationId, string owner, string repo, long? repositoryId, CancellationToken ct)
    {
        Calls.Add((installationId, owner, repo));
        RepositoryIds.Add(repositoryId);
        return Task.FromResult(Answer(installationId, owner, repo));
    }

    public Task<string> RenewAsync(long installationId, string owner, string repo, long? repositoryId, string refused, CancellationToken ct) =>
        ForRepositoryAsync(installationId, owner, repo, repositoryId, ct);

    /// <summary>What GitHub says of an installation (Active by default); throw from it for a failed call.</summary>
    public Func<long, GitHubInstallationState> State { get; set; } = _ => GitHubInstallationState.Active;

    public List<long> StateCalls { get; } = [];

    public Task<GitHubInstallationState> InstallationStateAsync(long installationId, CancellationToken ct)
    {
        StateCalls.Add(installationId);
        return Task.FromResult(State(installationId));
    }
}

public static class TestGitHub
{
    /// <summary>A GitHub connector on <paramref name="handler"/> (none: any request fails the test).</summary>
    public static GitHubConnector Connector(
        HttpMessageHandler? handler = null, ICredentialAccess? credentials = null, IGitHubAppTokens? tokens = null, GitHubOptions? options = null) =>
        new(handler is null ? TestOutbound.None : TestOutbound.On(handler),
            credentials ?? new FakeCredentialAccess(), tokens ?? new FakeGitHubAppTokens(), TestCredentials.App(), Options.Create(options ?? new GitHubOptions()),
            NullLogger<GitHubConnector>.Instance);
}
