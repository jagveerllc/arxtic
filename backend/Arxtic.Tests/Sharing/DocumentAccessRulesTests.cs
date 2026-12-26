using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.SignIn;
using Xunit;

namespace Arxtic.Tests.Sharing;

/// <summary>
/// The C16.1 level rules as a table (role × grant × restricted, and in the trash), a Link share against its link, link tokens and expiry,
/// and whether someone's email is verified.
/// </summary>
public sealed class DocumentAccessRulesTests
{
    [Theory]
    // role,              grant,               restricted, expected
    [InlineData("Owner", null, false, "Edit")]
    [InlineData("Admin", "Comment", false, "Edit")]
    [InlineData("Member", "View", false, "Edit")]
    [InlineData("Owner", null, true, "Edit")]
    [InlineData("Admin", "View", true, "Edit")]
    [InlineData("Member", null, true, null)]
    [InlineData("Member", "Comment", true, "Comment")]
    [InlineData("Member", "Edit", true, "Edit")]
    [InlineData("Viewer", null, false, "View")]
    [InlineData("Viewer", "View", false, "View")]
    [InlineData("Viewer", "Comment", false, "Comment")]
    [InlineData("Viewer", "Suggest", false, "Suggest")]
    [InlineData("Viewer", "Edit", false, "Suggest")]
    [InlineData("Viewer", null, true, null)]
    [InlineData("Viewer", "Comment", true, "Comment")]
    [InlineData("Viewer", "Edit", true, "Suggest")]
    [InlineData(null, null, false, null)]
    [InlineData(null, "View", false, "View")]
    [InlineData(null, "Comment", false, "Comment")]
    [InlineData(null, "Suggest", true, "Suggest")]
    [InlineData(null, "Edit", true, "Suggest")]
    [InlineData(null, null, true, null)]
    public void Effective_FollowsTheC16Matrix(string? role, string? grant, bool restricted, string? expected)
    {
        var level = DocumentAccess.Effective(
            role is null ? null : Enum.Parse<WorkspaceRole>(role), restricted, grant is null ? null : Enum.Parse<ShareAccess>(grant));

        level?.ToString().Should().Be(expected);
        if (expected is null)
            level.Should().BeNull();
    }

    [Theory]
    [InlineData("Owner", DocumentAccessLevel.Edit, DocumentAccessLevel.View)]
    [InlineData("Viewer", DocumentAccessLevel.Suggest, DocumentAccessLevel.View)]
    [InlineData("Viewer", DocumentAccessLevel.View, DocumentAccessLevel.View)]
    [InlineData("Member", null, null)]
    [InlineData(null, DocumentAccessLevel.Suggest, null)]
    public void InTheTrash_AMemberKeepsView_AndAGuestHasNothing(string? role, DocumentAccessLevel? level, DocumentAccessLevel? inTrash)
    {
        WorkspaceRole? own = role is null ? null : Enum.Parse<WorkspaceRole>(role);

        DocumentAccess.Now(own, trashed: true, level).Should().Be(inTrash);
        DocumentAccess.Now(own, trashed: false, level).Should().Be(level);
    }

    [Fact]
    public void ALinkShare_GrantsTheLowerOfItsAndTheLinks_OnlyWhileItsLinkIsCurrent()
    {
        var now = DateTime.UtcNow;
        var document = new Document(Guid.NewGuid(), Guid.NewGuid(), "Doc", Guid.NewGuid());
        var link = NewLink.Signed(document, ShareAccess.Comment, now.AddDays(1), Guid.NewGuid(), now);
        var share = DocumentShare.FromLink(link, Guid.NewGuid(), now);

        share.Grants(link, now).Should().Be(ShareAccess.Comment);
        link.Change(ShareAccess.View, null, now);
        share.Grants(link, now).Should().Be(ShareAccess.View, "lowering the link takes effect at once");
        share.Grants(null, now).Should().BeNull();
        share.Grants(NewLink.Signed(document, ShareAccess.Comment, null, Guid.NewGuid(), now), now).Should().BeNull("another link");
        link.Revoke(now);
        share.Grants(link, now).Should().BeNull();

        var expiring = NewLink.Signed(document, ShareAccess.Comment, now.AddMinutes(1), Guid.NewGuid(), now);
        DocumentShare.FromLink(expiring, Guid.NewGuid(), now).Grants(expiring, now.AddMinutes(2)).Should().BeNull("expired");
        DocumentShare.Direct(document, Guid.NewGuid(), ShareAccess.Comment, Guid.NewGuid(), now).Grants(null, now).Should().Be(ShareAccess.Comment);
    }

    [Fact]
    public void APublicPage_IsAlwaysView_AndCountsItsChanges()
    {
        var now = DateTime.UtcNow;
        var document = new Document(Guid.NewGuid(), Guid.NewGuid(), "Doc", Guid.NewGuid());
        var page = NewLink.PublicPage(document, showCitations: false, showWaiting: false, null, Guid.NewGuid(), now);
        page.Access.Should().Be(ShareAccess.View);
        page.SettingsVersion.Should().Be(1);
        page.ChangePage(showCitations: true, showWaiting: false, null, now);
        page.SettingsVersion.Should().Be(2);
        FluentActions.Invoking(() => page.Change(ShareAccess.Comment, null, now)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => DocumentShare.FromLink(page, Guid.NewGuid(), now)).Should().Throw<RuleException>("a public page grants no share");
    }

    [Fact]
    public void ALinksToken_IsFoundByItsHash_AndCanBeSealed()
    {
        var now = DateTime.UtcNow;
        var document = new Document(Guid.NewGuid(), Guid.NewGuid(), "Doc", Guid.NewGuid());
        var link = NewLink.Signed(document, ShareAccess.View, null, Guid.NewGuid(), now);
        var token = link.StoredToken;

        link.TokenHash.Should().Be(SecretTokens.Hash(token)).And.HaveLength(DocumentLink.TokenHashLength).And.MatchRegex("^[0-9a-f]{64}$");

        var envelope = TestCredentials.App().Seal(StoredSecrets.DocumentLink, link.Id, token);
        link.SealToken(envelope);
        (link.StoredToken, link.TokenHash).Should().Be((envelope, SecretTokens.Hash(token)));
        envelope.Length.Should().BeLessThan(DocumentLink.StoredTokenMaxLength);
        FluentActions.Invoking(() => link.SealToken(link.StoredToken)).Should().Throw<ArgumentException>("it is what is stored already");
        FluentActions.Invoking(() => link.SealToken("")).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(365 * 24 * 60, true)]
    [InlineData(365 * 24 * 60 + 1, false)]
    public void Expiry_IsInTheFuture_AndAtMostAYearAhead(int minutes, bool valid)
    {
        var now = DateTime.UtcNow;
        var act = () => DocumentLink.ValidExpiry(now.AddMinutes(minutes), now);

        if (valid)
            act.Should().NotThrow();
        else
            act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void AnEmail_IsVerifiedOnlyAsTheLastSignInSaid()
    {
        var user = new User("user|a", "Ada", "ada@example.com", emailVerified: true);
        user.EmailVerified.Should().BeTrue();

        user.Update("Ada", "ada@new.example.com", emailVerified: false, pictureUrl: null);
        (user.Email, user.EmailVerified).Should().Be(("ada@new.example.com", false));

        user.Update("Ada", "ada@new.example.com", emailVerified: true, pictureUrl: null);
        user.EmailVerified.Should().BeTrue();

        new User("user|b", "Bo", null, emailVerified: true).EmailVerified.Should().BeFalse("no email, nothing verified");
    }
}
