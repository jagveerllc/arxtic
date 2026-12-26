using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.Pipeline.Sweeps;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Collaboration;

/// <summary>
/// People's suggestions (CONTRACTS C20.4): entering suggesting mode registers the caller's suggestion with the collab
/// service; what they type (marks the collab service sanctioned) is the record, followed from the projection; editors
/// accept or reject, the author withdraws; the document's creator is told changes are waiting and the author how it
/// ended; one that never held a block goes after a day, one whose marks all went is orphaned.
/// </summary>
public sealed class PersonSuggestionsApiTests : IAsyncLifetime
{
    private CollaborationApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new CollaborationApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task EnteringSuggestingMode_RegistersTheCallersSuggestion_AndReusesItWhileNothingOfItIsResolved()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);

        var first = await StartAsync(_h.Member, doc);
        var again = await StartAsync(_h.Member, doc);
        var someoneElse = await StartAsync(_h.Owner, doc);

        again.Should().Be(first);
        someoneElse.Should().NotBe(first);
        _h.Collab.Registered.Should().Equal((doc, first, _h.Member.Id), (doc, first, _h.Member.Id), (doc, someoneElse, _h.Owner.Id));
        var stored = _h.Live.Store.Suggestions.Single(s => s.Id == first);
        (stored.AuthorKind, stored.AuthorUserId, stored.SectionId, stored.Status).Should()
            .Be((SuggestionAuthorKind.Person, _h.Member.Id, (Guid?)null, SuggestionStatus.Pending));
        stored.Blocks.Should().BeEmpty();
    }

    [Theory]
    [InlineData("viewer", HttpStatusCode.Forbidden)]
    [InlineData("guest", HttpStatusCode.NotFound)]
    [InlineData("other", HttpStatusCode.NotFound)]
    public async Task OnlyPeopleWhoCanSuggest_EnterSuggestingMode(string who, HttpStatusCode expected)
    {
        var doc = await _h.DocumentAsync();
        var user = who switch { "viewer" => _h.Viewer, "guest" => _h.GuestCommenter, _ => _h.Outsider };

        var response = await _h.As(user).PostAsync(_h.Url($"documents/{doc}/person-suggestion"), null);

        response.StatusCode.Should().Be(expected);
        _h.Collab.Registered.Should().BeEmpty();
    }

    [Fact]
    public async Task ASuggestShare_LetsAGuestAndAViewerSuggest_AndTakeTheirOwnBack_ButNotAccept()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);
        _h.Grants.Grant(_h.GuestCommenter, doc, DocumentAccessLevel.Suggest);
        _h.Grants.Grant(_h.Viewer, doc, DocumentAccessLevel.Suggest);

        await StartAsync(_h.Viewer, doc);
        var response = await _h.As(_h.GuestCommenter).PostAsync($"/api/shared/documents/{doc}/person-suggestion", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("suggestionId").GetGuid();
        _h.Collab.Registered.Should().Contain((doc, id, _h.GuestCommenter.Id));

        _h.Collab.SuggestAsPerson(doc, id, "replace", _h.Collab.BlockWith(doc, "Starter"), "Starter is $15");
        (await _h.As(_h.Viewer).PostAsync(_h.Url($"suggestions/{id}/accept"), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Viewer).PostAsync($"/api/shared/suggestions/{id}/reject", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "it isn't theirs");
        (await _h.As(_h.Outsider).PostAsync($"/api/shared/suggestions/{id}/reject", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.GuestCommenter).PostAsync($"/api/shared/suggestions/{id}/reject", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        _h.Live.Store.Suggestions.Single(s => s.Id == id).Status.Should().Be(SuggestionStatus.Rejected);
    }

    [Fact]
    public async Task AnUnreachableCollabService_Is502()
    {
        var doc = await _h.DocumentAsync();
        _h.Collab.FailAlways["RegisterSuggestion"] = new Arxtic.Application.Documents.Collab.CollabUnavailableException("Unreachable.");

        var response = await _h.As(_h.Member).PostAsync(_h.Url($"documents/{doc}/person-suggestion"), null);

        await CollaborationApiHarness.ExpectProblemAsync(response, HttpStatusCode.BadGateway, "collab-unavailable");
    }

    [Fact]
    public async Task The11thEntryInAMinute_Is429()
    {
        var doc = await _h.DocumentAsync();
        for (var i = 0; i < 10; i++)
            await StartAsync(_h.Member, doc);

        (await _h.As(_h.Member).PostAsync(_h.Url($"documents/{doc}/person-suggestion"), null)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task TheLifecycle_TypedBlocksAreFollowed_TheCreatorIsTold_AnAcceptChangesTheDocument_AndTheAuthorIsTold()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);
        var id = await StartAsync(_h.Member, doc);
        var starter = _h.Collab.BlockWith(doc, "Starter");
        _h.Collab.SuggestAsPerson(doc, id, "replace", starter, "Starter is $15");
        var added = _h.Collab.SuggestAsPerson(doc, id, "insert_after", starter, "Team is $20");

        var listed = (await ListAsync(_h.Admin, doc, shared: false)).Single(s => s.GetProperty("id").GetGuid() == id);

        listed.GetProperty("author").GetProperty("kind").GetString().Should().Be("Person");
        listed.GetProperty("author").GetProperty("userId").GetGuid().Should().Be(_h.Member.Id);
        listed.GetProperty("sectionId").ValueKind.Should().Be(JsonValueKind.Null);
        listed.GetProperty("summary").GetString().Should().Be("Max suggested changes to 2 blocks");
        listed.GetProperty("blocks").EnumerateArray().Select(b => b.GetString()).Should().BeEquivalentTo([starter, added]);
        listed.GetProperty("edits").EnumerateArray().Select(e => (e.GetProperty("block").GetString(), e.GetProperty("op").GetString(),
                e.GetProperty("verdict").GetString(), e.GetProperty("citations").GetArrayLength()))
            .Should().BeEquivalentTo([(starter, "replace", "Ok", 0), (added, "insert", "Ok", 0)]);
        var waiting = _h.Notifications.Notifications.Should().ContainSingle(n => n.Kind == NotificationKind.ChangesWaiting).Subject;
        (waiting.UserId, waiting.SuggestionId, waiting.SectionId).Should().Be((_h.Owner.Id, id, (Guid?)null));

        var accepted = await _h.As(_h.Owner).PostAsync(_h.Url($"suggestions/{id}/accept"), null);

        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().Should().Be("Accepted");
        _h.Collab.ProjectionOf(doc).Blocks.Select(b => b.Markdown).Should().Contain(["Starter is $15", "Team is $20"]);
        _h.Live.Documents.Documents.Single(d => d.Id == doc).LastEditedByUserId.Should().Be(_h.Owner.Id);
        var told = _h.Notifications.Notifications.Should().ContainSingle(n => n.Kind == NotificationKind.SuggestionResolved).Subject;
        (told.UserId, told.SuggestionId, told.ActorUserId).Should().Be((_h.Member.Id, id, _h.Owner.Id));
        told.Title.Should().Be("Olivia accepted your suggestion");

        (await StartAsync(_h.Member, doc)).Should().NotBe(id, "a resolved suggestion isn't reused");
    }

    [Fact]
    public async Task Viewers_DontSeeAPersonsPendingSuggestion_Commenters_Do()
    {
        var doc = await _h.DocumentAsync();
        var id = await StartAsync(_h.Member, doc);
        _h.Collab.SuggestAsPerson(doc, id, "replace", _h.Collab.BlockWith(doc, "Pro"), "Pro is $35");

        var viewer = await ListAsync(_h.Viewer, doc, shared: false);
        var guest = await ListAsync(_h.GuestViewer, doc, shared: true);
        var commenter = await ListAsync(_h.GuestCommenter, doc, shared: true);

        viewer.Should().BeEmpty();
        guest.Should().BeEmpty();
        commenter.Should().ContainSingle(s => s.GetProperty("id").GetGuid() == id);
    }

    [Fact]
    public async Task PartlyAccepting_ThenRejectingTheRest_IsPartiallyAccepted()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);
        var id = await StartAsync(_h.Member, doc);
        var starter = _h.Collab.SuggestAsPerson(doc, id, "replace", _h.Collab.BlockWith(doc, "Starter"), "Starter is $15");
        _h.Collab.SuggestAsPerson(doc, id, "replace", _h.Collab.BlockWith(doc, "Pro"), "Pro is $35");

        var some = await _h.As(_h.Owner).PostAsJsonAsync(_h.Url($"suggestions/{id}/accept"), new { blocks = new[] { starter } });
        var rest = await _h.As(_h.Owner).PostAsync(_h.Url($"suggestions/{id}/reject"), null);

        (await some.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().Should().Be("Pending");
        (await rest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().Should().Be("PartiallyAccepted");
        _h.Collab.ProjectionOf(doc).Blocks.Select(b => b.Markdown).Should().Contain("Starter is $15").And.Contain("Pro is $30");
        _h.Notifications.Notifications.Should().ContainSingle(n => n.Kind == NotificationKind.SuggestionResolved && n.Title == "Olivia partly accepted your suggestion");
    }

    [Fact]
    public async Task TheAuthor_WithdrawsTheirOwn_ButCantAcceptIt_AndOthersCantWithdrawIt()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);
        var id = await StartAsync(_h.Member, doc);
        _h.Collab.SuggestAsPerson(doc, id, "replace", _h.Collab.BlockWith(doc, "Pro"), "Pro is $35");
        _h.Live.Factory.Workspaces.Members.Single(m => m.WorkspaceId == _h.Acme.Id && m.UserId == _h.Member.Id)
            .SetRole(Arxtic.Domain.Workspaces.WorkspaceRole.Viewer);
        _h.Grants.Grant(_h.Member, doc, Arxtic.Application.Documents.DocumentAccessLevel.Comment);

        var accept = await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{id}/accept"), null);
        var byGuest = await _h.As(_h.GuestCommenter).PostAsync(_h.Url($"suggestions/{id}/reject"), null);
        var withdraw = await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{id}/reject"), null);

        accept.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        byGuest.StatusCode.Should().Be(HttpStatusCode.NotFound, "a guest has no member route");
        withdraw.StatusCode.Should().Be(HttpStatusCode.OK, await withdraw.Content.ReadAsStringAsync());
        var view = await withdraw.Content.ReadFromJsonAsync<JsonElement>();
        view.GetProperty("status").GetString().Should().Be("Rejected");
        view.GetProperty("resolvedBy").GetProperty("id").GetGuid().Should().Be(_h.Member.Id, "shown as withdrawn by its author");
        _h.Notifications.Notifications.Should().NotContain(n => n.Kind == NotificationKind.SuggestionResolved, "nobody else resolved it");
        _h.Collab.ProjectionOf(doc).Blocks.Select(b => b.Markdown).Should().Contain("Pro is $30");
    }

    [Fact]
    public async Task TheSweep_FollowsTypedBlocks_AndTellsTheCreatorOnce_ThenAgainForNewBlocks()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);
        var id = await StartAsync(_h.Member, doc);
        _h.Collab.SuggestAsPerson(doc, id, "replace", _h.Collab.BlockWith(doc, "Pro"), "Pro is $35");

        await _h.RunSweepAsync<PersonSuggestionSweep>();
        await _h.RunSweepAsync<PersonSuggestionSweep>();
        var once = _h.Notifications.Notifications.Single(n => n.Kind == NotificationKind.ChangesWaiting);
        once.MarkRead(DateTime.UtcNow);
        _h.Collab.SuggestAsPerson(doc, id, "replace", _h.Collab.BlockWith(doc, "Starter"), "Starter is $15");
        await _h.RunSweepAsync<PersonSuggestionSweep>();

        _h.Live.Store.Suggestions.Single(s => s.Id == id).Blocks.Should().HaveCount(2);
        _h.Notifications.Notifications.Count(n => n.Kind == NotificationKind.ChangesWaiting).Should().Be(2);
        _h.Live.Store.Suggestions.Single(s => s.Id == id).Summary.Should().Be("Max suggested changes to 2 blocks");
    }

    [Fact]
    public async Task TheCreatorsOwnSuggestion_TellsNobodyItIsWaiting()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);
        var id = await StartAsync(_h.Owner, doc);
        _h.Collab.SuggestAsPerson(doc, id, "replace", _h.Collab.BlockWith(doc, "Pro"), "Pro is $35");

        await _h.RunSweepAsync<PersonSuggestionSweep>();

        _h.Notifications.Notifications.Should().BeEmpty();
    }

    [Fact]
    public async Task OneThatNeverHeldABlock_IsLeftByTheOrphanSweep_AndDeletedAfterADay()
    {
        var doc = await _h.DocumentAsync();
        var waiting = await StartAsync(_h.Member, doc);
        var old = Suggestion.ForPerson(Guid.NewGuid(), _h.Acme.Id, doc, _h.Owner.Id, "Olivia", DateTime.UtcNow.AddHours(-25));
        _h.Live.Store.Suggestions.Add(old);
        // Someone edits, so the stored projection is newer than both.
        _h.Collab.Edit(doc, _h.Collab.BlockWith(doc, "Starter"), "Starter is $13");
        Backdate(waiting, TimeSpan.FromMinutes(5));

        await _h.RunSweepAsync<SuggestionOrphanSweep>();
        await _h.RunSweepAsync<PersonSuggestionSweep>();

        _h.Live.Store.Suggestions.Single(s => s.Id == waiting).Status.Should().Be(SuggestionStatus.Pending, "it waits for its author to type");
        _h.Live.Store.Suggestions.Should().NotContain(s => s.Id == old.Id, "it never held a block in a day");
    }

    [Fact]
    public async Task OneWhoseMarksAllWent_IsOrphaned()
    {
        var doc = await _h.DocumentAsync();
        var id = await StartAsync(_h.Member, doc);
        _h.Collab.SuggestAsPerson(doc, id, "replace", _h.Collab.BlockWith(doc, "Pro"), "Pro is $35");
        await _h.RunSweepAsync<PersonSuggestionSweep>();
        _h.Collab.DeleteSuggestionText(doc, id);
        Backdate(id, TimeSpan.FromMinutes(5));
        _h.Collab.Edit(doc, _h.Collab.BlockWith(doc, "Starter"), "Starter is $13");

        await _h.RunSweepAsync<SuggestionOrphanSweep>();

        _h.Live.Store.Suggestions.Single(s => s.Id == id).Status.Should().Be(SuggestionStatus.Orphaned);
    }

    [Fact]
    public async Task AcceptingAPersonsChange_InsideALiveSection_PassesItOnToTheSectionsThatReadIt()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);
        var blocks = _h.Collab.BlockIds(doc);
        var section = (await _h.Live.CreateSectionAsync(doc, new { title = "Pricing", placement = new { wrapBlocks = blocks } }))
            .GetProperty("id").GetGuid();
        var reader = (await _h.Live.CreateSectionAsync(doc, new { title = "Compare", mode = "Watch", inputs = new[] { new { kind = "Section", sectionId = section } } }))
            .GetProperty("id").GetGuid();
        var dependent = _h.Live.Store.Sections.Single(s => s.Id == reader);
        dependent.TakePendingInputs();
        var id = await StartAsync(_h.Member, doc);
        _h.Collab.SuggestAsPerson(doc, id, "replace", _h.Collab.BlockIds(doc, section)[1], "Starter is $15");

        (await _h.As(_h.Owner).PostAsync(_h.Url($"suggestions/{id}/accept"), null)).StatusCode.Should().Be(HttpStatusCode.OK);

        _h.Collab.MarkdownOf(doc, section).Should().Contain("Starter is $15");
        dependent.InputsChangedBy.Should().Be(Arxtic.Domain.Pipeline.TriggerType.UpstreamChange);
    }

    private void Backdate(Guid suggestionId, TimeSpan by)
    {
        var suggestion = _h.Live.Store.Suggestions.Single(s => s.Id == suggestionId);
        typeof(Suggestion).GetProperty(nameof(Suggestion.CreatedAt))!.SetValue(suggestion, suggestion.CreatedAt - by);
    }

    private async Task<Guid> StartAsync(User user, Guid documentId)
    {
        var response = await _h.As(user).PostAsync(_h.Url($"documents/{documentId}/person-suggestion"), null);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("suggestionId").GetGuid();
    }

    private async Task<IReadOnlyList<JsonElement>> ListAsync(User user, Guid documentId, bool shared)
    {
        if (shared)
        {
            // Outside the workspace's routes: the same query with no workspace slug, as a guest reads.
            await using var scope = _h.Live.Factory.Services.CreateAsyncScope();
            var mediator = scope.ServiceProvider.GetRequiredService<MediatR.IMediator>();
            var views = await mediator.Send(new ListSuggestionsQuery(user.Sub, null, documentId, null));
            return JsonSerializer.SerializeToElement(views, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            }).EnumerateArray().ToList();
        }
        var response = await _h.As(user).GetAsync(_h.Url($"documents/{documentId}/suggestions"));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
    }
}
