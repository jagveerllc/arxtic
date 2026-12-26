using Arxtic.Application.Common;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Xunit;

namespace Arxtic.Tests.Sources;

/// <summary>How connectors get at a project's accounts, and the values the app encrypts itself (CONTRACTS C33.2, C33.3).</summary>
public class CredentialTests
{
    private static readonly Guid Project = Guid.NewGuid();
    private readonly FakeOutsideAccounts _accounts = new();

    private CredentialAccess Access => new(_accounts, _accounts);

    [Fact]
    public async Task AProjectWithoutAnAccount_SaysWhatToConnect()
    {
        _accounts.Add(Guid.NewGuid(), ConnectorType.GoogleDrive, signedIn: true);

        var act = () => Access.GetAsync(Project, ConnectorType.GoogleDrive, default);

        var thrown = (await act.Should().ThrowAsync<CredentialMissingException>()).Which;
        (thrown.Message, thrown.Code, thrown.Status).Should().Be(("Connect Google in this project's sources.", "credential-missing", 422));
    }

    [Fact]
    public async Task AConnector_GetsATokenAndTheSettings_AndPrintingThemShowsNoToken()
    {
        var account = _accounts.Add(Project, ConnectorType.Slack, "T1", details: """{"teamDomain":"acme"}""", signedIn: true);

        var credential = await Access.GetAsync(Project, ConnectorType.Slack, default);

        (credential.Id, credential.Kind, credential.AccessToken, credential.AccountId).Should().Be((account.Id, CredentialKind.OAuth, "access-1", "T1"));
        credential.Settings.GetProperty("teamDomain").GetString().Should().Be("acme");
        credential.ToString().Should().NotContain("access-1");
    }

    [Fact]
    public async Task TheGitHubApp_HasNoToken_AndStopsWhenGitHubSaysItIsGone()
    {
        var account = _accounts.Add(Project, ConnectorType.GitHub, "42", "GitHub (octo-org)");
        var credential = await Access.GetAsync(Project, ConnectorType.GitHub, default);
        (credential.Kind, credential.Token, credential.AccountId).Should().Be((CredentialKind.GitHubApp, null, "42"));

        account.RefusedAt = _accounts.Now;

        await Access.Invoking(a => a.GetAsync(Project, ConnectorType.GitHub, default)).Should().ThrowAsync<ConnectAgainException>()
            .WithMessage("GitHub (octo-org) isn't connected any more. Connect it again.");
    }

    [Fact]
    public async Task ARefusedToken_MeansConnectingAgain()
    {
        _accounts.Add(Project, ConnectorType.Notion, signedIn: true);
        var credential = await Access.GetAsync(Project, ConnectorType.Notion, default);

        await Access.Invoking(a => a.RenewAsync(credential, default)).Should().ThrowAsync<ConnectAgainException>();
        await Access.Invoking(a => a.GetAsync(Project, ConnectorType.Notion, default)).Should().ThrowAsync<ConnectAgainException>();
    }

    [Fact]
    public void AStoredSecret_OpensOnlyInItsOwnPlace_AndWithASecretFromBefore()
    {
        var id = Guid.NewGuid();
        var stored = TestCredentials.App(TestCredentials.OtherSecret).Seal(StoredSecrets.Hook, id, "the-secret");

        stored.Should().NotContain("the-secret");
        var rotated = TestCredentials.App(TestCredentials.Secret, TestCredentials.OtherSecret);
        rotated.Open(StoredSecrets.Hook, id, stored).Should().Be("the-secret");
        rotated.Open(StoredSecrets.Hook, Guid.NewGuid(), stored).Should().BeNull("it's another source's");
        rotated.Open(StoredSecrets.DocumentLink, id, stored).Should().BeNull("it's for something else");
        rotated.Open(StoredSecrets.Hook, id, "not one of ours").Should().BeNull();
        TestCredentials.App().Open(StoredSecrets.Hook, id, stored).Should().BeNull("this server doesn't know the old secret");
    }

    [Fact]
    public void ARefusal_NeverEchoesMoreThanAShortReason()
    {
        new CredentialRejectedException(ConnectorType.Slack, new string('x', 1000)).Reason.Should().HaveLength(300);
        new CredentialRejectedException(ConnectorType.Slack, " ").Message.Should().Be("Reconnect Slack: the provider refused it.");
    }
}
