using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Arxtic.Tests.Sharing.SharingHarness;

namespace Arxtic.Tests.Sharing;

/// <summary>
/// Groups for sharing (CONTRACTS C16.8): Owners and Admins make groups of members and guests, members who edit share
/// a document with a group, and every member of the group gets a Group share that follows the group: people joining
/// and leaving, the level changing, the group share or the group going (with the C16.7 disconnects). Also the guests
/// limit, the share dialog, "Shared with me", candidates, names, roles and the activity log.
/// </summary>
public sealed class GroupSharingApiTests : IAsyncLifetime
{
    private SharingHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new SharingHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task EditGrants_RespectThePersonsCurrentWorkspaceRole()
    {
        _h.Doc.SetRestricted(true);
        _h.Sharing.Shares.Add(DocumentShare.Direct(_h.Doc, _h.Viewer.Id, ShareAccess.Edit, _h.Owner.Id, DateTime.UtcNow));
        var grants = new DocumentShareGrants(_h.Sharing, TimeProvider.System);
        (await grants.HiddenFromAsync(_h.Acme.Id, _h.Viewer.Id, WorkspaceRole.Viewer, default)).Should().NotContain(_h.Doc.Id);
        (await grants.HiddenFromAsync(_h.Acme.Id, _h.Viewer.Id, WorkspaceRole.Viewer, default, toEdit: true)).Should().Contain(_h.Doc.Id);
        (await grants.HiddenFromAsync(_h.Acme.Id, _h.Viewer.Id, WorkspaceRole.Member, default, toEdit: true)).Should().NotContain(_h.Doc.Id);
    }

    [Fact]
    public async Task SharingWithAGroup_GivesEachMemberAShare_ThatFollowsTheGroup()
    {
        var owner = _h.As(_h.Owner);
        var group = await CreateGroupAsync(owner, "Client team");
        await AddAsync(owner, group, _h.Tess);
        await AddAsync(owner, group, _h.Viewer2);

        var created = await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/group-shares"), new { groupId = group, access = "Comment" }),
            HttpStatusCode.Created);
        var groupShareId = created.GetProperty("id").GetGuid();
        (created.GetProperty("group").GetProperty("name").GetString(), created.GetProperty("group").GetProperty("memberCount").GetInt32(),
                created.GetProperty("access").GetString(), created.GetProperty("createdBy").GetProperty("name").GetString())
            .Should().Be(("Client team", 2, "Comment", "Olivia"));
        _h.Sharing.Shares.Should().HaveCount(2).And.OnlyContain(s => s.Source == ShareSource.Group && s.GroupShareId == groupShareId);

        // Tess is a guest now, Vic (a Viewer) can comment, and the dialog shows the group, not its members one by one.
        (await _h.As(_h.Tess).GetFromJsonAsync<JsonElement>($"/api/shared/documents/{_h.Doc.Id}")).GetProperty("access").GetString().Should().Be("Comment");
        (await _h.As(_h.Viewer2).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}"))).GetProperty("access").GetString().Should().Be("Comment");
        var shared = (await _h.As(_h.Tess).GetFromJsonAsync<JsonElement>("/api/shared")).EnumerateArray().Single();
        shared.GetProperty("sharedBy").GetProperty("name").GetString().Should().Be("Olivia");
        var sharing = await owner.GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}/sharing"));
        sharing.GetProperty("shares").GetArrayLength().Should().Be(0);
        sharing.GetProperty("groups").EnumerateArray().Single().GetProperty("id").GetGuid().Should().Be(groupShareId);
        sharing.GetProperty("guests").GetProperty("count").GetInt32().Should().Be(1, "Tess; Vic is a member");

        // Someone who joins later gets the share; the person routes can't touch a Group share.
        await AddAsync(owner, group, _h.Uma);
        (await _h.As(_h.Uma).GetFromJsonAsync<JsonElement>($"/api/shared/documents/{_h.Doc.Id}")).GetProperty("access").GetString().Should().Be("Comment");
        var umasShare = _h.Sharing.Shares.Single(s => s.UserId == _h.Uma.Id);
        (await owner.PutAsJsonAsync(_h.Url($"document-shares/{umasShare.Id}"), new { access = "View" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await owner.DeleteAsync(_h.Url($"document-shares/{umasShare.Id}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Lowering the group share lowers every member's and closes their connections.
        var lowered = _h.Clock.Freeze();
        (await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"document-group-shares/{groupShareId}"), new { access = "View" }), HttpStatusCode.OK))
            .GetProperty("access").GetString().Should().Be("View");
        _h.Sharing.Shares.Should().HaveCount(3).And.OnlyContain(s => s.Access == ShareAccess.View);
        var disconnect = _h.Collab.UserDisconnects.Should().ContainSingle().Subject;
        (disconnect.DocumentId, disconnect.IssuedBefore).Should().Be((_h.Doc.Id, lowered));
        disconnect.UserIds.Should().Equal(new[] { _h.Tess.Id, _h.Viewer2.Id, _h.Uma.Id }.Order());

        // Leaving the group takes the share away.
        _h.Clock.Now = lowered.AddSeconds(1);
        (await owner.DeleteAsync(_h.Url($"groups/{group}/members/{_h.Tess.Id}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _h.As(_h.Tess).GetAsync($"/api/shared/documents/{_h.Doc.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _h.Collab.Disconnects.Should().Equal((_h.Doc.Id, _h.Tess.Id, lowered.AddSeconds(1)));
        (await owner.DeleteAsync(_h.Url($"groups/{group}/members/{_h.Tess.Id}"))).StatusCode.Should().Be(HttpStatusCode.NotFound, "not in it any more");

        // Stopping sharing with the group takes everyone's away.
        (await owner.DeleteAsync(_h.Url($"document-group-shares/{groupShareId}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _h.Sharing.Shares.Should().BeEmpty();
        _h.Factory.ShareGroups.Shares.Should().BeEmpty();
        _h.Collab.UserDisconnects.Last().UserIds.Should().BeEquivalentTo([_h.Viewer2.Id, _h.Uma.Id]);
        (await _h.As(_h.Viewer2).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}"))).GetProperty("access").GetString().Should().Be("View");

        var actions = _h.Factory.Activity.Entries.Select(e => e.Action).ToList();
        actions.Should().Equal(
            WorkspaceActions.GroupCreated, WorkspaceActions.GroupMemberAdded, WorkspaceActions.GroupMemberAdded, WorkspaceActions.GroupShareAdded,
            WorkspaceActions.GroupMemberAdded, WorkspaceActions.GroupShareChanged, WorkspaceActions.GroupMemberRemoved, WorkspaceActions.GroupShareRemoved);
        _h.Factory.Activity.Entries.Should().OnlyContain(e => e.Subject == "Client team");
        _h.Factory.Activity.Entries.Single(e => e.Action == WorkspaceActions.GroupShareChanged)
            .Should().Match<WorkspaceActivity>(e => e.TargetId == _h.Doc.Id && e.From == "Comment" && e.To == "View");
    }

    [Fact]
    public async Task DeletingAGroup_EndsItsShares_AndDisconnectsTheirHolders()
    {
        var owner = _h.As(_h.Owner);
        var second = _h.AddDocument(_h.Acme, _h.Roadmap, _h.Owner, "Second");
        var group = await CreateGroupAsync(owner, "Board");
        await AddAsync(owner, group, _h.Gus);
        await AddAsync(owner, group, _h.Gwen);
        foreach (var document in new[] { _h.Doc, second })
            await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{document.Id}/group-shares"), new { groupId = group, access = "View" }),
                HttpStatusCode.Created);
        _h.Sharing.Shares.Should().HaveCount(4);
        // Gus also has his own share of the second document, which stays.
        _h.Share(second, _h.Gus, ShareAccess.Comment);

        var detail = await owner.GetFromJsonAsync<JsonElement>(_h.Url($"groups/{group}"));
        detail.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("user").GetProperty("name").GetString()).Should().Equal("Gus", "Gwen");
        detail.GetProperty("members")[0].GetProperty("isMember").GetBoolean().Should().BeFalse();
        detail.GetProperty("documents").EnumerateArray().Select(d => d.GetProperty("title").GetString()).Should().BeEquivalentTo("Competitor brief", "Second");
        (detail.GetProperty("documentCount").GetInt32(), detail.GetProperty("canManage").GetBoolean()).Should().Be((2, true));

        var at = _h.Clock.Freeze();
        (await owner.DeleteAsync(_h.Url($"groups/{group}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _h.Sharing.Shares.Should().ContainSingle().Which.Source.Should().Be(ShareSource.Direct);
        _h.Factory.ShareGroups.Groups.Should().BeEmpty();
        _h.Factory.ShareGroups.Members.Should().BeEmpty();
        _h.Factory.ShareGroups.Shares.Should().BeEmpty();
        _h.Collab.UserDisconnects.Select(d => (d.DocumentId, d.IssuedBefore)).Should().BeEquivalentTo([(_h.Doc.Id, at), (second.Id, at)]);
        (await _h.As(_h.Gwen).GetFromJsonAsync<JsonElement>("/api/shared")).GetArrayLength().Should().Be(0);
        (await _h.As(_h.Gus).GetFromJsonAsync<JsonElement>("/api/shared")).GetArrayLength().Should().Be(1, "his own share stays");
        (await owner.GetAsync(_h.Url($"groups/{group}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _h.Factory.Activity.Entries.Last().Should().Match<WorkspaceActivity>(e => e.Action == WorkspaceActions.GroupDeleted && e.Subject == "Board");
    }

    [Fact]
    public async Task SharingWithAGroup_TellsThePeopleItGivesSomething()
    {
        var owner = _h.As(_h.Owner);
        var group = await CreateGroupAsync(owner, "Client team");
        foreach (var person in new[] { _h.Tess, _h.Viewer2, _h.Member, _h.Owner })
            await AddAsync(owner, group, person);
        var notifications = (InMemoryNotificationRepository)_h.Factory.Services.GetRequiredService<INotificationRepository>();

        await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/group-shares"), new { groupId = group, access = "View" }),
            HttpStatusCode.Created);

        // At View only the guest gains anything; Olivia shared it, and Max and Vic read it already.
        var told = notifications.Notifications.Should().ContainSingle(n => n.Kind == NotificationKind.ShareInvitation).Subject;
        (told.UserId, told.DocumentId, told.ActorUserId).Should().Be((_h.Tess.Id, _h.Doc.Id, _h.Owner.Id));
        told.Title.Should().Be("Olivia shared Competitor brief with you");
        told.Body.Should().Be("Through the group Client team. You can view it.");

        // At Comment the Viewer gains comments too.
        await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/group-shares"), new { groupId = group, access = "Comment" }),
            HttpStatusCode.Created);
        notifications.Notifications.Where(n => n.Kind == NotificationKind.ShareInvitation).Select(n => n.UserId).Distinct()
            .Should().BeEquivalentTo([_h.Tess.Id, _h.Viewer2.Id]);
        notifications.Notifications.Last(n => n.UserId == _h.Viewer2.Id).Body.Should().Be("Through the group Client team. You can view and comment on it.");
    }

    [Fact]
    public async Task Groups_AreManagedByOwnersAndAdmins_AndUsedByMembersWhoEdit()
    {
        var group = await CreateGroupAsync(_h.As(_h.Admin), "Contractors");
        await AddAsync(_h.As(_h.Admin), group, _h.Tess);

        var member = _h.As(_h.Member);
        (await member.GetFromJsonAsync<JsonElement>(_h.Url("groups"))).EnumerateArray().Single().GetProperty("memberCount").GetInt32().Should().Be(1);
        (await member.GetFromJsonAsync<JsonElement>(_h.Url($"groups/{group}"))).GetProperty("canManage").GetBoolean().Should().BeFalse();
        (await member.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/group-shares"), new { groupId = group, access = "View" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await member.PostAsJsonAsync(_h.Url("groups"), new { name = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await member.PutAsJsonAsync(_h.Url($"groups/{group}"), new { name = "Renamed" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await member.PutAsync(_h.Url($"groups/{group}/members/{_h.Uma.Id}"), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await member.DeleteAsync(_h.Url($"groups/{group}"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await member.PostAsJsonAsync(_h.Url($"groups/{group}/candidates"), new { q = "uma" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var viewer = _h.As(_h.Viewer);
        (await viewer.GetAsync(_h.Url("groups"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/group-shares"), new { groupId = group, access = "View" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}/sharing"))).GetProperty("groups").GetArrayLength()
            .Should().Be(1, "anyone who reads the dialog sees who has access");

        // Another workspace's group, or its document, is unknown.
        var theirs = await CreateGroupAsync(_h.As(_h.Outsider), "Theirs", _h.Other);
        (await _h.As(_h.Owner).PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/group-shares"), new { groupId = theirs, access = "View" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Owner).GetAsync(_h.Url($"groups/{theirs}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Outsider).PostAsJsonAsync(_h.Url($"documents/{_h.Foreign.Id}/group-shares", _h.Other), new { groupId = group, access = "View" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Tess).GetAsync(_h.Url("groups"))).StatusCode.Should().Be(HttpStatusCode.NotFound, "guests have no workspace routes");
    }

    [Fact]
    public async Task GroupShares_RefuseEditAndTheTrash_ButAreRemovedInTheTrash()
    {
        var owner = _h.As(_h.Owner);
        var group = await CreateGroupAsync(owner, "Partners");
        await AddAsync(owner, group, _h.Tess);

        var edit = await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/group-shares"), new { groupId = group, access = "Edit" });
        (edit.StatusCode, await ProblemTypeAsync(edit)).Should().Be((HttpStatusCode.UnprocessableEntity, "share-level-not-allowed"));
        var share = await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/group-shares"), new { groupId = group, access = "View" }),
            HttpStatusCode.Created);
        var again = await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/group-shares"), new { groupId = group, access = "Comment" }),
            HttpStatusCode.Created);
        again.GetProperty("id").GetGuid().Should().Be(share.GetProperty("id").GetGuid(), "sharing again changes the level");
        _h.Sharing.Shares.Should().ContainSingle().Which.Access.Should().Be(ShareAccess.Comment);

        _h.Doc.MoveToTrash(DateTime.UtcNow);
        var trashed = await owner.PutAsJsonAsync(_h.Url($"document-group-shares/{share.GetProperty("id").GetGuid()}"), new { access = "View" });
        (trashed.StatusCode, await ProblemTypeAsync(trashed)).Should().Be((HttpStatusCode.Conflict, "document-in-trash"));
        (await owner.DeleteAsync(_h.Url($"document-group-shares/{share.GetProperty("id").GetGuid()}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _h.Sharing.Shares.Should().BeEmpty();
    }

    [Fact]
    public async Task GroupNames_AreTrimmedAndUniqueIgnoringCase()
    {
        var owner = _h.As(_h.Owner);
        var created = await JsonAsync(await owner.PostAsJsonAsync(_h.Url("groups"), new { name = "  Client \n team " }), HttpStatusCode.Created);
        created.GetProperty("name").GetString().Should().Be("Client team");
        var id = created.GetProperty("id").GetGuid();

        var taken = await owner.PostAsJsonAsync(_h.Url("groups"), new { name = "CLIENT TEAM" });
        (taken.StatusCode, await ProblemTypeAsync(taken)).Should().Be((HttpStatusCode.Conflict, "group-name-taken"));
        (await owner.PostAsJsonAsync(_h.Url("groups"), new { name = "   " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await owner.PostAsJsonAsync(_h.Url("groups"), new { name = new string('x', 65) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var other = await CreateGroupAsync(owner, "Board");
        var clash = await owner.PutAsJsonAsync(_h.Url($"groups/{other}"), new { name = "client TEAM" });
        (clash.StatusCode, await ProblemTypeAsync(clash)).Should().Be((HttpStatusCode.Conflict, "group-name-taken"));
        (await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"groups/{id}"), new { name = "Client Team" }), HttpStatusCode.OK))
            .GetProperty("name").GetString().Should().Be("Client Team", "changing only the case is a rename");
        (await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"groups/{id}"), new { name = "Client Team" }), HttpStatusCode.OK))
            .GetProperty("name").GetString().Should().Be("Client Team");

        (await owner.GetFromJsonAsync<JsonElement>(_h.Url("groups"))).EnumerateArray().Select(g => g.GetProperty("name").GetString())
            .Should().Equal("Board", "Client Team");
        _h.Factory.Activity.Entries.Where(e => e.Action == WorkspaceActions.GroupRenamed)
            .Should().ContainSingle().Which.Should().Match<WorkspaceActivity>(e => e.From == "Client team" && e.To == "Client Team");
        (await CreateGroupAsync(_h.As(_h.Outsider), "Client team", _h.Other)).Should().NotBeEmpty("names are unique per workspace");
    }

    [Fact]
    public async Task Members_AreAddedOnce_AndGroupsAndMembersAreCapped()
    {
        var owner = _h.As(_h.Owner);
        var group = await CreateGroupAsync(owner, "Readers");
        var first = await JsonAsync(await owner.PutAsync(_h.Url($"groups/{group}/members/{_h.Viewer.Id}"), null), HttpStatusCode.OK);
        (first.GetProperty("user").GetProperty("name").GetString(), first.GetProperty("isMember").GetBoolean(), first.GetProperty("role").GetString())
            .Should().Be(("Vera", true, "Viewer"));
        await JsonAsync(await owner.PutAsync(_h.Url($"groups/{group}/members/{_h.Viewer.Id}"), null), HttpStatusCode.OK);
        _h.Factory.ShareGroups.Members.Should().ContainSingle();
        _h.Factory.Activity.Entries.Count(e => e.Action == WorkspaceActions.GroupMemberAdded).Should().Be(1, "adding again changes nothing");
        (await owner.PutAsync(_h.Url($"groups/{group}/members/{Guid.NewGuid()}"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var acme = _h.Factory.ShareGroups;
        var full = acme.Groups.Single();
        for (var i = acme.Members.Count; i < ShareGroup.MaxMembers; i++)
            acme.Members.Add(new ShareGroupMember(full, Guid.NewGuid(), DateTime.UtcNow));
        var tooMany = await owner.PutAsync(_h.Url($"groups/{group}/members/{_h.Tess.Id}"), null);
        tooMany.StatusCode.Should().Be(HttpStatusCode.Conflict);

        for (var i = acme.Groups.Count; i < ShareGroup.MaxPerWorkspace; i++)
            acme.Groups.Add(new ShareGroup(_h.Acme.Id, $"Group {i}", _h.Owner.Id, DateTime.UtcNow));
        (await owner.PostAsJsonAsync(_h.Url("groups"), new { name = "One more" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task TheGuestsLimit_CountsEveryNewGuestAGroupWouldBring()
    {
        await using var h = new SharingHarness();
        TestWorkspaces.SetPlan(h.Acme, TestWorkspaces.Limited("guests", 2));
        var owner = h.As(h.Owner);
        var group = await CreateGroupAsync(owner, "Agency", h: h);
        foreach (var person in new[] { h.Gus, h.Gwen, h.Tess, h.Viewer })
            await AddAsync(owner, group, person, h);

        // Three guests (Vera is a member) into a limit of two: refused, and nothing is shared.
        var refused = await owner.PostAsJsonAsync(h.Url($"documents/{h.Doc.Id}/group-shares"), new { groupId = group, access = "View" });
        refused.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        (problem.GetProperty("type").GetString(), problem.GetProperty("limit").GetString(), problem.GetProperty("max").GetInt32())
            .Should().Be(("limit-reached", "guests", 2));
        h.Sharing.Shares.Should().BeEmpty();
        h.Factory.ShareGroups.Shares.Should().BeEmpty();

        // Without Tess it fits; adding her back to a group that shares something would pass the limit.
        (await owner.DeleteAsync(h.Url($"groups/{group}/members/{h.Tess.Id}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await owner.PostAsJsonAsync(h.Url($"documents/{h.Doc.Id}/group-shares"), new { groupId = group, access = "View" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var tess = await owner.PutAsync(h.Url($"groups/{group}/members/{h.Tess.Id}"), null);
        (tess.StatusCode, await ProblemTypeAsync(tess)).Should().Be((HttpStatusCode.PaymentRequired, "limit-reached"));
        (await owner.PutAsync(h.Url($"groups/{group}/members/{h.Viewer2.Id}"), null)).StatusCode.Should().Be(HttpStatusCode.OK, "members never count");

        // An existing guest never counts: Gus already is one through the group.
        var other = await CreateGroupAsync(owner, "Gus alone", h: h);
        await AddAsync(owner, other, h.Gus, h);
        (await owner.PostAsJsonAsync(h.Url($"documents/{h.Doc.Id}/group-shares"), new { groupId = other, access = "Comment" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await h.As(h.Gus).GetFromJsonAsync<JsonElement>($"/api/shared/documents/{h.Doc.Id}")).GetProperty("access").GetString()
            .Should().Be("Comment", "the higher of his two groups' levels");
    }

    [Fact]
    public async Task Candidates_AreMembersAndGuestsByPrefix_PlusOneExactMatch_LeavingOutTheGroup()
    {
        var owner = _h.As(_h.Owner);
        _h.Share(_h.Doc, _h.Gus, ShareAccess.View);
        var group = await CreateGroupAsync(owner, "Mixed");
        await AddAsync(owner, group, _h.Viewer);

        async Task<string[]> CandidatesAsync(string q) =>
            (await FindAsync(owner, _h.Url($"groups/{group}/candidates"), q))
            .EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToArray();

        (await CandidatesAsync("gus")).Should().Equal("Gus");
        (await CandidatesAsync("max")).Should().Equal("Max");
        (await CandidatesAsync("ver")).Should().BeEmpty("Vera is in the group");
        (await CandidatesAsync("tes")).Should().BeEmpty("Tess is neither a member nor a guest");
        (await _h.As(_h.Tess, emailVerified: true).GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        var exact = (await FindAsync(owner, _h.Url($"groups/{group}/candidates"), _h.Tess.Email!))[0];
        exact.GetProperty("name").GetString().Should().Be("Tess");
        (exact.GetProperty("isMember").GetBoolean(), exact.GetProperty("role").ValueKind).Should().Be((false, JsonValueKind.Null));
        exact.TryGetProperty("email", out _).Should().BeFalse();
        (await owner.PostAsJsonAsync(_h.Url($"groups/{group}/candidates"), new { q = "ab" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ---- helpers ----

    private async Task<Guid> CreateGroupAsync(HttpClient client, string name, Workspace? workspace = null, SharingHarness? h = null) =>
        (await JsonAsync(await client.PostAsJsonAsync((h ?? _h).Url("groups", workspace), new { name }), HttpStatusCode.Created))
            .GetProperty("id").GetGuid();

    private async Task AddAsync(HttpClient client, Guid group, Arxtic.Domain.Users.User person, SharingHarness? h = null) =>
        await JsonAsync(await client.PutAsync((h ?? _h).Url($"groups/{group}/members/{person.Id}"), null), HttpStatusCode.OK);
}
