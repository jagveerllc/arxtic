using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Reviews;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Tests.Collaboration;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>
/// Document reviews through the API (CONTRACTS C12.2), everything in memory: editors verify, Owners and Admins set the
/// owner and the intervals, Viewers and guests only see the state; the owner is reminded once when due and once when
/// overdue, verifying clears it, and home's Needs review lists what the caller owns that is due.
/// </summary>
public sealed class DocumentReviewApiTests : IAsyncLifetime
{
    private CollaborationApiHarness _h = null!;
    private Guid _doc;

    public async Task InitializeAsync()
    {
        _h = new CollaborationApiHarness();
        _doc = await _h.DocumentAsync();
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private InMemoryDocumentReviewRepository Reviews =>
        (InMemoryDocumentReviewRepository)_h.Live.Factory.Services.GetRequiredService<IDocumentReviewRepository>();

    [Fact]
    public async Task ADocumentNobodyReviewed_HasNoReview_AndTheDetailSaysWhoMayDoWhat()
    {
        (await GetJsonAsync(_h.Owner, _h.Url($"documents/{_doc}"))).GetProperty("review").ValueKind.Should().Be(JsonValueKind.Null);

        var asMember = await GetJsonAsync(_h.Member, Review());
        asMember.GetProperty("review").ValueKind.Should().Be(JsonValueKind.Null);
        asMember.GetProperty("intervalDays").ValueKind.Should().Be(JsonValueKind.Null);
        asMember.GetProperty("effectiveIntervalDays").GetInt32().Should().Be(90);
        asMember.GetProperty("intervalSource").GetString().Should().Be("Default");
        asMember.GetProperty("verifications").GetArrayLength().Should().Be(0);
        (asMember.GetProperty("canVerify").GetBoolean(), asMember.GetProperty("canAssign").GetBoolean()).Should().Be((true, false));

        var asAdmin = await GetJsonAsync(_h.Admin, Review());
        (asAdmin.GetProperty("canVerify").GetBoolean(), asAdmin.GetProperty("canAssign").GetBoolean()).Should().Be((true, true));
        var asViewer = await GetJsonAsync(_h.Viewer, Review());
        (asViewer.GetProperty("canVerify").GetBoolean(), asViewer.GetProperty("canAssign").GetBoolean()).Should().Be((false, false));
    }

    [Fact]
    public async Task AMember_Verifies_AndEveryViewOfTheDocumentShowsIt()
    {
        var detail = await JsonAsync(await _h.As(_h.Member).PostAsJsonAsync(Verify(), new { note = "  Checked the prices  " }), HttpStatusCode.OK);

        var review = detail.GetProperty("review");
        review.GetProperty("state").GetString().Should().Be("Verified");
        review.GetProperty("verifiedBy").GetProperty("name").GetString().Should().Be("Max");
        review.GetProperty("owner").ValueKind.Should().Be(JsonValueKind.Null);
        review.GetProperty("changedSinceVerified").GetBoolean().Should().BeFalse();
        var verifiedAt = review.GetProperty("verifiedAt").GetDateTime();
        review.GetProperty("dueAt").GetDateTime().Should().Be(verifiedAt.AddDays(90));
        var history = detail.GetProperty("verifications").EnumerateArray().Should().ContainSingle().Subject;
        history.GetProperty("note").GetString().Should().Be("Checked the prices");
        history.GetProperty("verifiedBy").GetProperty("id").GetGuid().Should().Be(_h.Member.Id);

        (await GetJsonAsync(_h.Viewer, _h.Url($"documents/{_doc}"))).GetProperty("review").GetProperty("state").GetString().Should().Be("Verified");
        var listed = (await GetJsonAsync(_h.Viewer, _h.Url("documents"))).EnumerateArray().Single(d => d.GetProperty("id").GetGuid() == _doc);
        listed.GetProperty("review").GetProperty("verifiedAt").GetDateTime().Should().Be(verifiedAt);
        // Guests see the badge on the shared route, and nothing more.
        var shared = await GetJsonAsync(_h.GuestViewer, CollaborationApiHarness.Shared($"documents/{_doc}"));
        shared.GetProperty("review").GetProperty("state").GetString().Should().Be("Verified");
        (await _h.As(_h.GuestViewer).GetAsync(Review())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.GuestCommenter).PostAsJsonAsync(Verify(), new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // A person's edit after it: changed since verified.
        _h.Live.Documents.Documents.Single(d => d.Id == _doc).MarkEdited(_h.Owner.Id);
        (await GetJsonAsync(_h.Member, Review())).GetProperty("review").GetProperty("changedSinceVerified").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task ViewersCantVerify_MembersCantAssign_OutsidersDontSeeIt()
    {
        (await _h.As(_h.Viewer).PostAsJsonAsync(Verify(), new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Member).PutAsJsonAsync(Review(), new { ownerUserId = _h.Member.Id })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Outsider).GetAsync(Review())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Outsider).GetAsync(_h.Url($"documents/{_doc}/review", _h.Other))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        Reviews.Reviews.Should().BeEmpty();
    }

    [Fact]
    public async Task AnAdmin_SetsTheOwnerAndInterval_TheOwnerBeingAMemberWhoEdits()
    {
        var viewer = await _h.As(_h.Admin).PutAsJsonAsync(Review(), new { ownerUserId = _h.Viewer.Id });
        viewer.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a Viewer can't verify what they'd own");
        (await _h.As(_h.Admin).PutAsJsonAsync(Review(), new { ownerUserId = _h.Outsider.Id })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _h.As(_h.Admin).PutAsJsonAsync(Review(), new { ownerUserId = _h.GuestCommenter.Id })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _h.As(_h.Admin).PutAsJsonAsync(Review(), new { ownerUserId = _h.Member.Id, intervalDays = 0 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _h.As(_h.Admin).PutAsJsonAsync(Review(), new { ownerUserId = _h.Member.Id, intervalDays = 731 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var detail = await JsonAsync(await _h.As(_h.Admin).PutAsJsonAsync(Review(), new { ownerUserId = _h.Member.Id, intervalDays = 14 }), HttpStatusCode.OK);
        detail.GetProperty("intervalDays").GetInt32().Should().Be(14);
        var review = detail.GetProperty("review");
        review.GetProperty("owner").GetProperty("name").GetString().Should().Be("Max");
        review.GetProperty("state").GetString().Should().Be("Due", "a document never verified is due once it has an owner");
        review.GetProperty("intervalDays").GetInt32().Should().Be(14);
        review.GetProperty("intervalSource").GetString().Should().Be("Document");

        // Nobody, and the project's interval: the review is gone, as nobody owns or verified it.
        var cleared = await JsonAsync(await _h.As(_h.Owner).PutAsJsonAsync(Review(), new { ownerUserId = (Guid?)null, intervalDays = (int?)null }), HttpStatusCode.OK);
        cleared.GetProperty("review").ValueKind.Should().Be(JsonValueKind.Null);
        cleared.GetProperty("intervalSource").GetString().Should().Be("Default");
    }

    [Fact]
    public async Task TheProjectsDefault_AppliesToItsDocumentsWithoutTheirOwn()
    {
        var settings = _h.Url($"projects/{_h.Live.Roadmap.Id}/review-settings");
        var before = await GetJsonAsync(_h.Viewer, settings);
        before.GetProperty("intervalDays").ValueKind.Should().Be(JsonValueKind.Null);
        before.GetProperty("defaultIntervalDays").GetInt32().Should().Be(90);
        before.GetProperty("weeklyChecks").GetBoolean().Should().BeFalse("they cost the workspace AI usage");
        (await _h.As(_h.Member).PutAsJsonAsync(settings, new { intervalDays = 30 })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Owner).PutAsJsonAsync(settings, new { intervalDays = 0 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _h.As(_h.Outsider).GetAsync(_h.Url($"projects/{_h.Live.Roadmap.Id}/review-settings", _h.Other))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var saved = await JsonAsync(await _h.As(_h.Owner).PutAsJsonAsync(settings, new { intervalDays = 30, weeklyChecks = true }), HttpStatusCode.OK);
        (saved.GetProperty("intervalDays").GetInt32(), saved.GetProperty("weeklyChecks").GetBoolean()).Should().Be((30, true));
        var review = (await JsonAsync(await _h.As(_h.Member).PostAsync(Verify(), null), HttpStatusCode.OK)).GetProperty("review");
        review.GetProperty("intervalSource").GetString().Should().Be("Project");
        review.GetProperty("dueAt").GetDateTime().Should().Be(review.GetProperty("verifiedAt").GetDateTime().AddDays(30));

        // The document's own interval wins over its project's.
        await JsonAsync(await _h.As(_h.Owner).PutAsJsonAsync(Review(), new { intervalDays = 7 }), HttpStatusCode.OK);
        (await GetJsonAsync(_h.Member, Review())).GetProperty("review").GetProperty("intervalSource").GetString().Should().Be("Document");
    }

    [Fact]
    public async Task ADocumentInTheTrash_CantBeVerifiedOrReassigned()
    {
        (await _h.As(_h.Owner).DeleteAsync(_h.Url($"documents/{_doc}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        await CollaborationApiHarness.ExpectProblemAsync(await _h.As(_h.Member).PostAsJsonAsync(Verify(), new { }), HttpStatusCode.Conflict, "document-in-trash");
        await CollaborationApiHarness.ExpectProblemAsync(
            await _h.As(_h.Owner).PutAsJsonAsync(Review(), new { ownerUserId = _h.Member.Id }), HttpStatusCode.Conflict, "document-in-trash");
        var detail = await GetJsonAsync(_h.Owner, Review());
        (detail.GetProperty("canVerify").GetBoolean(), detail.GetProperty("canAssign").GetBoolean()).Should().Be((false, false));
    }

    [Fact]
    public async Task TheOwner_IsRemindedOnceWhenDue_OnceMoreWhenOverdue_AndVerifyingClearsIt()
    {
        await JsonAsync(await _h.As(_h.Admin).PutAsJsonAsync(Review(), new { ownerUserId = _h.Member.Id }), HttpStatusCode.OK);

        await _h.RunSweepAsync<ReviewReminderSweep>();
        await _h.RunSweepAsync<ReviewReminderSweep>();
        var reminder = _h.Notifications.Notifications.Should().ContainSingle().Subject;
        reminder.UserId.Should().Be(_h.Member.Id);
        reminder.Kind.Should().Be(NotificationKind.ReviewDue);
        reminder.Title.Should().Be("Review Competitor brief: you own it, and it hasn't been verified yet");
        var inbox = await GetJsonAsync(_h.Member, "/api/notifications");
        inbox.GetProperty("items").EnumerateArray().Single().GetProperty("url").GetString().Should().EndWith($"/d/{_doc}?review=open");

        // Needs review on home lists it for its owner only.
        (await GetJsonAsync(_h.Member, _h.Url("needs-review"))).EnumerateArray().Select(d => d.GetProperty("id").GetGuid()).Should().Equal(_doc);
        (await GetJsonAsync(_h.Owner, _h.Url("needs-review"))).GetArrayLength().Should().Be(0);

        // A week later it is overdue: the same notification, refreshed.
        Reviews.Backdate(_doc, TimeSpan.FromDays(8));
        await _h.RunSweepAsync<ReviewReminderSweep>();
        await _h.RunSweepAsync<ReviewReminderSweep>();
        _h.Notifications.Notifications.Should().ContainSingle().Which.Title.Should().Be("Competitor brief still hasn't been verified");
        (await GetJsonAsync(_h.Member, Review())).GetProperty("review").GetProperty("state").GetString().Should().Be("Overdue");

        // Verifying marks it read and takes it off Needs review; nothing more is sent until it is due again.
        await JsonAsync(await _h.As(_h.Owner).PostAsJsonAsync(Verify(), new { }), HttpStatusCode.OK);
        _h.Notifications.Notifications.Single().ReadAt.Should().NotBeNull();
        (await GetJsonAsync(_h.Member, _h.Url("needs-review"))).GetArrayLength().Should().Be(0);
        await _h.RunSweepAsync<ReviewReminderSweep>();
        _h.Notifications.Notifications.Should().ContainSingle();

        // Ninety days on, the owner hears again, about the new due date.
        Reviews.Backdate(_doc, TimeSpan.FromDays(91));
        await _h.RunSweepAsync<ReviewReminderSweep>();
        _h.Notifications.Notifications.Should().HaveCount(2);
        _h.Notifications.Notifications.Last().Title.Should().Be("Competitor brief is due for review");
        _h.Notifications.Notifications.Last().Body.Should().StartWith("Last verified on ");
    }

    [Fact]
    public async Task AnOwnerWhoCantEditItAnyMore_IsntReminded()
    {
        await JsonAsync(await _h.As(_h.Admin).PutAsJsonAsync(Review(), new { ownerUserId = _h.Member.Id }), HttpStatusCode.OK);
        _h.Live.Factory.Workspaces.Members.Single(m => m.WorkspaceId == _h.Acme.Id && m.UserId == _h.Member.Id)
            .SetRole(Arxtic.Domain.Workspaces.WorkspaceRole.Viewer);

        await _h.RunSweepAsync<ReviewReminderSweep>();

        _h.Notifications.Notifications.Should().BeEmpty();
        Reviews.Reviews.Single().RemindedStage.Should().Be(ReviewReminder.Due, "recorded, so it isn't tried again for this due date");
    }

    [Fact]
    public async Task ADocumentInTheTrash_IsntRemindedAbout()
    {
        await JsonAsync(await _h.As(_h.Admin).PutAsJsonAsync(Review(), new { ownerUserId = _h.Member.Id }), HttpStatusCode.OK);
        (await _h.As(_h.Owner).DeleteAsync(_h.Url($"documents/{_doc}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        await _h.RunSweepAsync<ReviewReminderSweep>();

        _h.Notifications.Notifications.Should().BeEmpty();
        Reviews.Reviews.Single().RemindedStage.Should().BeNull("the trash waits; it may come back");
    }

    private string Review() => _h.Url($"documents/{_doc}/review");

    private string Verify() => _h.Url($"documents/{_doc}/review/verify");

    private async Task<JsonElement> GetJsonAsync(Arxtic.Domain.Users.User user, string url) =>
        await JsonAsync(await _h.As(user).GetAsync(url), HttpStatusCode.OK);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
