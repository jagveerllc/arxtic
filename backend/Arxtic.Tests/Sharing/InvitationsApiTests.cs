using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Arxtic.Tests.Sharing.SharingHarness;

namespace Arxtic.Tests.Sharing;

/// <summary>Invitations by email through the API (CONTRACTS C16.10): sending, accepting, ending, and who sees the address.</summary>
public sealed class InvitationsApiTests : IAsyncLifetime
{
    private SharingHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new SharingHarness();
        _h.Clock.Freeze();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task AnInvitation_IsEmailedByAccounts_AndBecomesAShare_ForWhoVerifiedTheAddress()
    {
        var sent = await InviteAsync(" Gus@Example.com ", "Comment");
        sent.GetProperty("sent").GetBoolean().Should().BeTrue();
        sent.GetProperty("address").GetString().Should().Be("gus@example.com");
        var email = Emails().Should().ContainSingle().Subject;
        email.GetProperty("fromSub").GetString().Should().Be(_h.Member.Sub);
        email.GetProperty("address").GetString().Should().Be("gus@example.com");
        email.GetProperty("title").GetString().Should().Be("Competitor brief");
        email.GetProperty("url").GetString().Should().Be($"https://arxtic.example.com/invited/{_h.Doc.Id}");

        // Not for somebody else, nor for the address before it is verified: the same answer as for no invitation at all.
        foreach (var other in new[] { _h.As(_h.Gwen, emailVerified: true), _h.As(_h.Gus) })
        {
            var refused = await AcceptAsync(other);
            refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ProblemTypeAsync(refused)).Should().Be("link-not-found");
        }

        var gus = _h.As(_h.Gus, emailVerified: true);
        var opened = await JsonAsync(await AcceptAsync(gus), HttpStatusCode.OK);
        (opened.GetProperty("access").GetString(), opened.GetProperty("url").GetString()).Should().Be(("Comment", $"/shared/d/{_h.Doc.Id}"));
        var share = _h.Sharing.Shares.Should().ContainSingle().Subject;
        (share.UserId, share.Source, share.CreatedByUserId).Should().Be((_h.Gus.Id, ShareSource.Direct, _h.Member.Id));
        _h.Sharing.Invitations.Should().BeEmpty("nothing keeps the address");
        // The email's link still opens it.
        (await AcceptAsync(gus)).StatusCode.Should().Be(HttpStatusCode.OK);

        var log = _h.Factory.Activity.Entries.Where(e => e.TargetId == _h.Doc.Id).ToList();
        log.Select(e => e.Action).Should().Equal(WorkspaceActions.InvitationSent, WorkspaceActions.InvitationAccepted);
        JsonSerializer.Serialize(log).Should().NotContainEquivalentOf("gus@example.com");
    }

    [Fact]
    public async Task InvitingAgain_ChangesTheOneInvitation_AndSendsAnotherEmail()
    {
        await InviteAsync("gus@example.com", "View");
        _h.Clock.Now += TimeSpan.FromDays(29);
        await InviteAsync("GUS@example.com", "Suggest");

        var invitation = _h.Sharing.Invitations.Should().ContainSingle().Subject;
        (invitation.Access, invitation.ExpiresAt).Should().Be((ShareAccess.Suggest, _h.Clock.GetUtcNow().UtcDateTime.AddDays(30)));
        Emails().Select(e => e.GetProperty("idempotencyKey").GetString()).Should().OnlyHaveUniqueItems().And.HaveCount(2);
    }

    [Theory]
    [InlineData("skipped", false)]
    [InlineData("too-many-invitations", false)]
    [InlineData("queued", true)]
    public async Task WithoutAnEmail_TheSenderGetsTheLinkToPassOn(string answer, bool away)
    {
        _h.Factory.Accounts.Email = answer;
        _h.Factory.Accounts.Away = away;
        var sent = await InviteAsync("gus@example.com", "View");
        sent.GetProperty("sent").GetBoolean().Should().BeFalse();
        sent.GetProperty("url").GetString().Should().EndWith($"/invited/{_h.Doc.Id}");
        _h.Factory.Accounts.Away = false;
        (await AcceptAsync(_h.As(_h.Gus, emailVerified: true))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AnInvitation_EndsWhenItIsWithdrawn_OrAfter30Days()
    {
        var id = (await InviteAsync("gus@example.com", "View")).GetProperty("id").GetGuid();
        (await _h.As(_h.Viewer).DeleteAsync(_h.Url($"document-invitations/{id}"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Outsider).DeleteAsync(_h.Url($"document-invitations/{id}", _h.Other))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Admin).DeleteAsync(_h.Url($"document-invitations/{id}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var gus = _h.As(_h.Gus, emailVerified: true);
        (await AcceptAsync(gus)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _h.Factory.Activity.Entries[^1].Action.Should().Be(WorkspaceActions.InvitationWithdrawn);

        await InviteAsync("gus@example.com", "View");
        _h.Doc.MoveToTrash(_h.Clock.GetUtcNow().UtcDateTime);
        (await AcceptAsync(gus)).StatusCode.Should().Be(HttpStatusCode.NotFound, "the document is in the trash");
        _h.Doc.RestoreFromTrash(_h.Clock.GetUtcNow().UtcDateTime);

        _h.Clock.Now += DocumentInvitation.Lifetime;
        (await AcceptAsync(gus)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SharingAsync(_h.Member)).GetProperty("invitations").GetArrayLength().Should().Be(0);
        await using var scope = _h.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetServices<IScheduledSweep>().OfType<LinkExpirySweep>().Single().SweepAsync(CancellationToken.None);
        _h.Sharing.Invitations.Should().BeEmpty();
    }

    [Fact]
    public async Task OnlyWhoCanEdit_Invites_AndSeesTheAddress()
    {
        (await PostAsync(_h.Viewer, "gus@example.com", "View")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PostAsync(_h.Gwen, "gus@example.com", "View")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await PostAsync(_h.Member, "not an address", "View")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var edit = await PostAsync(_h.Member, "gus@example.com", "Edit");
        (await ProblemTypeAsync(edit)).Should().Be("share-level-not-allowed");
        Emails().Should().BeEmpty();

        await InviteAsync("gus@example.com", "View");
        var shown = (await SharingAsync(_h.Member)).GetProperty("invitations").EnumerateArray().Single();
        shown.GetProperty("address").GetString().Should().Be("gus@example.com");
        (await SharingAsync(_h.Viewer)).GetProperty("invitations").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task AMember_WhoIsInvited_OpensItInTheirWorkspace_WithoutAShareTheyDontNeed()
    {
        await InviteAsync("vera@example.com", "View");
        var opened = await JsonAsync(await AcceptAsync(_h.As(_h.Viewer, emailVerified: true)), HttpStatusCode.OK);
        opened.GetProperty("url").GetString().Should().Be($"/w/{_h.Acme.Slug}/d/{_h.Doc.Id}");
        _h.Sharing.Shares.Should().BeEmpty();
        _h.Sharing.Invitations.Should().BeEmpty();
    }

    private Task<HttpResponseMessage> PostAsync(User by, string address, string access) =>
        _h.As(by).PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/invitations"), new { address, access });

    private async Task<JsonElement> InviteAsync(string address, string access) =>
        await JsonAsync(await PostAsync(_h.Member, address, access), HttpStatusCode.Created);

    private Task<HttpResponseMessage> AcceptAsync(HttpClient client) => client.PostAsync($"/api/shared/documents/{_h.Doc.Id}/accept-invitation", null);

    private async Task<JsonElement> SharingAsync(User user) =>
        await _h.As(user).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}/sharing"));

    private List<JsonElement> Emails() =>
        _h.Factory.Accounts.Requests.Where(r => r.Line == "POST /v1/emails/invitations").Select(r => r.Body).ToList();
}
