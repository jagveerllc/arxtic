using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentAssertions;
using Xunit;
using static Arxtic.Tests.Sharing.SharingHarness;

namespace Arxtic.Tests.Sharing;

/// <summary>
/// Restricted documents (CONTRACTS C16.9): who keeps access when one is restricted, which levels shares give there, and
/// what a copy inherits. What every route answers the people who are shut out is in <see cref="AccessMatrixTests"/>, and
/// what the workspace's lists leave out in <see cref="PostgresRestrictedDocumentsTests"/>.
/// </summary>
public sealed class RestrictedDocumentsApiTests : IAsyncLifetime
{
    private readonly SharingHarness _h = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task Restricting_KeepsTheCallerAndTheCreatorAtEdit_AndClosesEveryConnection()
    {
        var document = _h.AddDocument(_h.Acme, _h.Roadmap, _h.Member, "Salaries");
        var at = _h.Clock.Freeze();

        var view = await RestrictAsync(_h.Admin, document);

        view.GetProperty("restricted").GetBoolean().Should().BeTrue();
        view.GetProperty("shares").EnumerateArray().Select(s => (s.GetProperty("user").GetProperty("name").GetString(), s.GetProperty("access").GetString()))
            .Should().Equal([("Max", "Edit")], "Max made it; Ada is an Admin, so she needs no share");
        _h.Collab.Disconnects.Should().Equal((document.Id, null, at));
        (await AccessAsync(_h.Owner, document)).Should().Be("Edit");
        (await AccessAsync(_h.Member, document)).Should().Be("Edit");
        (await AccessAsync(_h.Viewer, document)).Should().BeNull();
        _h.Factory.Activity.Entries.Should().ContainSingle(e => e.Action == WorkspaceActions.DocumentRestricted && e.ActorUserId == _h.Admin.Id);

        await RestrictAsync(_h.Member, document, restricted: false);

        (await AccessAsync(_h.Viewer, document)).Should().Be("View");
        _h.Sharing.Shares.Should().ContainSingle("opening it keeps the shares").Which.UserId.Should().Be(_h.Member.Id);
        _h.Collab.Disconnects.Should().HaveCount(1);
        _h.Factory.Activity.Entries.Should().ContainSingle(e => e.Action == WorkspaceActions.DocumentOpened && e.ActorUserId == _h.Member.Id);
    }

    [Fact]
    public async Task AMemberWhoRestrictsSomeoneElsesDocument_RaisesTheirOwnShare()
    {
        _h.Share(_h.Doc, _h.Member, ShareAccess.Comment);

        await RestrictAsync(_h.Member, _h.Doc);

        _h.Sharing.Shares.Should().ContainSingle().Which.Should().Match<DocumentShare>(s => s.UserId == _h.Member.Id && s.Access == ShareAccess.Edit);
        (await AccessAsync(_h.Member, _h.Doc)).Should().Be("Edit");
    }

    [Fact]
    public async Task Restricting_StopsSectionsOfOtherDocumentsFromReadingItsSections()
    {
        var other = _h.AddDocument(_h.Acme, _h.Roadmap, _h.Owner, "Summary");
        LiveSection Section(Document document, params SectionInputSpec[] inputs)
        {
            var section = new LiveSection(document.Id, _h.Acme.Id, "Numbers", "", LiveSectionMode.KeepCurrent, ChangesMode.AskFirst,
                SectionRhythm.OnChange("UTC"), AddPosition.Top, _h.Owner.Id, DateTime.UtcNow, DateTime.UtcNow);
            section.SetInputs(inputs, DateTime.UtcNow);
            _h.Store.Sections.Add(section);
            return section;
        }
        var numbers = Section(_h.Doc);
        var here = Section(_h.Doc, new SectionInputSpec(SectionInputKind.Section, numbers.Id));
        var elsewhere = Section(other, new SectionInputSpec(SectionInputKind.Section, numbers.Id));

        await RestrictAsync(_h.Owner, _h.Doc);

        here.Inputs.Should().ContainSingle();
        elsewhere.Inputs.Should().BeEmpty();
        var refused = await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"sections/{elsewhere.Id}"),
            new { inputs = new[] { new { kind = "Section", sectionId = numbers.Id } } });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Shares_GiveEditOnlyToMembersWhoEdit_AndLinksNever()
    {
        await RestrictAsync(_h.Owner, _h.Doc);

        foreach (var refused in new[] { _h.Viewer, _h.Tess })
            (await ShareAsync(refused, "Edit")).Should().Be((HttpStatusCode.UnprocessableEntity, "share-level-not-allowed"), refused.Name);
        var link = await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "Edit" });
        (link.StatusCode, await ProblemTypeAsync(link)).Should().Be((HttpStatusCode.UnprocessableEntity, "share-level-not-allowed"));

        foreach (var level in new[] { "View", "Comment", "Suggest", "Edit" })
        {
            (await ShareAsync(_h.Member, level)).Status.Should().Be(HttpStatusCode.Created, level);
            (await AccessAsync(_h.Member, _h.Doc)).Should().Be(level);
            var rename = await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}"), new { brief = level });
            rename.StatusCode.Should().Be(level == "Edit" ? HttpStatusCode.OK : HttpStatusCode.Forbidden, level);
        }
        (await ShareAsync(_h.Admin, "View")).Should().Be((HttpStatusCode.UnprocessableEntity, "share-not-needed"));
    }

    [Fact]
    public async Task AGroupAtEdit_GivesMembersEdit_AndEveryoneElseSuggest()
    {
        var owner = _h.As(_h.Owner);
        await RestrictAsync(_h.Owner, _h.Doc);
        var group = (await JsonAsync(await owner.PostAsJsonAsync(_h.Url("groups"), new { name = "Finance" }), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        foreach (var person in new[] { _h.Member, _h.Viewer, _h.Tess })
            await JsonAsync(await owner.PutAsync(_h.Url($"groups/{group}/members/{person.Id}"), null), HttpStatusCode.OK);

        await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/group-shares"), new { groupId = group, access = "Edit" }), HttpStatusCode.Created);

        (await AccessAsync(_h.Member, _h.Doc)).Should().Be("Edit");
        (await AccessAsync(_h.Viewer, _h.Doc)).Should().Be("Suggest");
        (await _h.As(_h.Tess).GetFromJsonAsync<JsonElement>($"/api/shared/documents/{_h.Doc.Id}")).GetProperty("access").GetString().Should().Be("Suggest");
    }

    [Fact]
    public async Task Candidates_AreMembersToo_UntilTheyCanEdit()
    {
        async Task<List<string>> Names(string q) =>
            (await FindAsync(_h.As(_h.Owner), _h.Url($"documents/{_h.Doc.Id}/share-candidates"), q))
                .EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToList();
        await RestrictAsync(_h.Owner, _h.Doc);

        (await Names("max")).Should().Equal("Max");
        (await Names("ada")).Should().BeEmpty("Admins always have access");
        _h.Share(_h.Doc, _h.Member, ShareAccess.Suggest);
        (await Names("max")).Should().Equal("Max");
        _h.Sharing.Shares.Single().ChangeAccess(ShareAccess.Edit, DateTime.UtcNow);
        (await Names("max")).Should().BeEmpty();
    }

    [Fact]
    public async Task ACopy_IsRestrictedToThePersonWhoMadeIt()
    {
        await RestrictAsync(_h.Owner, _h.Doc);
        _h.Share(_h.Doc, _h.Member, ShareAccess.Edit);
        _h.Share(_h.Doc, _h.Viewer, ShareAccess.View);

        var copy = await JsonAsync(await _h.As(_h.Member).PostAsync(_h.Url($"documents/{_h.Doc.Id}/duplicate"), null), HttpStatusCode.Created);

        copy.GetProperty("restricted").GetBoolean().Should().BeTrue();
        var made = _h.Documents.Documents.Single(d => d.Id == copy.GetProperty("id").GetGuid());
        (await AccessAsync(_h.Member, made)).Should().Be("Edit");
        (await AccessAsync(_h.Viewer, made)).Should().BeNull();
    }

    private async Task<JsonElement> RestrictAsync(User who, Document document, bool restricted = true) =>
        await JsonAsync(await _h.As(who).PutAsJsonAsync(_h.Url($"documents/{document.Id}/restricted"), new { restricted }), HttpStatusCode.OK);

    /// <summary>The member's level on the document, or null when it isn't found.</summary>
    private async Task<string?> AccessAsync(User who, Document document)
    {
        var response = await _h.As(who).GetAsync(_h.Url($"documents/{document.Id}"));
        return response.StatusCode == HttpStatusCode.NotFound ? null : (await JsonAsync(response, HttpStatusCode.OK)).GetProperty("access").GetString();
    }

    private async Task<(HttpStatusCode Status, string? Problem)> ShareAsync(User who, string access)
    {
        var response = await _h.As(_h.Owner).PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/shares"), new { userId = who.Id, access });
        return (response.StatusCode, response.IsSuccessStatusCode ? null : await ProblemTypeAsync(response));
    }
}
