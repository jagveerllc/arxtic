using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Pipeline.Runs;
using Arxtic.Application.Pipeline.Sweeps;
using Arxtic.Tests.Fakes;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Users;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// Suggestions, notifications and needs-review through the API (CONTRACTS C12): Members accept, reject, accept some
/// blocks or accept all; a resolved suggestion is 409 <c>suggestion-resolved</c>; blocks that don't hold it are 422
/// <c>invalid-patch</c>; Viewers see no pending suggestions and can't resolve; other workspaces find nothing; the inbox
/// is the caller's own.
/// </summary>
public sealed class SuggestionsApiTests : IAsyncLifetime
{
    private LiveSectionsApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new LiveSectionsApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task AMember_AcceptsASuggestion_TheTextChanges_DependentsAreMarked_AndItCantBeResolvedTwice()
    {
        var (doc, section, blocks) = await SectionAsync();
        var reader = await _h.CreateSectionAsync(doc, new { title = "Compare", mode = "Watch", inputs = new[] { new { kind = "Section", sectionId = section } } });
        var suggestion = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));

        var listed = await GetAsync(_h.Member, $"documents/{doc}/suggestions?status=Pending");
        var view = listed.EnumerateArray().Should().ContainSingle().Subject;
        view.GetProperty("id").GetGuid().Should().Be(suggestion);
        view.GetProperty("sectionId").GetGuid().Should().Be(section);
        view.GetProperty("author").GetProperty("kind").GetString().Should().Be("Section");
        view.GetProperty("summary").GetString().Should().Be("Prices rose.");
        view.GetProperty("status").GetString().Should().Be("Pending");
        view.GetProperty("blocks").GetArrayLength().Should().BeGreaterThan(0);
        var edit = view.GetProperty("edits").EnumerateArray().Single();
        (edit.GetProperty("block").GetString(), edit.GetProperty("op").GetString(), edit.GetProperty("status").GetString())
            .Should().Be((blocks[1], "replace", "Pending"));
        edit.GetProperty("citations").EnumerateArray().Single().GetProperty("quote").GetString().Should().Be("Starter costs $15");

        var response = await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{suggestion}/accept"), null);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var accepted = await response.Content.ReadFromJsonAsync<JsonElement>();
        accepted.GetProperty("status").GetString().Should().Be("Accepted");
        accepted.GetProperty("resolvedBy").GetProperty("id").GetGuid().Should().Be(_h.Member.Id);
        _h.Collab.MarkdownOf(doc, section).Should().Contain("Starter is $15");
        var dependent = _h.Store.Sections.Single(s => s.Id == reader.GetProperty("id").GetGuid());
        dependent.InputsChangedBy.Should().Be(TriggerType.UpstreamChange, "accepted content reaches the sections that read it");
        _h.Store.Sections.Single(s => s.Id == section).PendingSuggestions.Should().Be(0);

        var again = await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{suggestion}/reject"), null);
        await ExpectProblemAsync(again, HttpStatusCode.Conflict, "suggestion-resolved");
    }

    [Fact]
    public async Task Rejecting_KeepsTheText_AndAcceptingSomeBlocks_LeavesTheRestPending()
    {
        var (doc, section, blocks) = await SectionAsync();
        var first = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"), (blocks[2], "Pro is $40"));

        var partly = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"suggestions/{first}/accept"), new { blocks = new[] { blocks[1] } });

        partly.StatusCode.Should().Be(HttpStatusCode.OK, await partly.Content.ReadAsStringAsync());
        var view = await partly.Content.ReadFromJsonAsync<JsonElement>();
        view.GetProperty("status").GetString().Should().Be("Pending", "its edit on the other block still waits");
        view.GetProperty("edits").EnumerateArray().Select(e => e.GetProperty("status").GetString()).Should().Equal("Accepted", "Pending");
        _h.Collab.MarkdownOf(doc, section).Should().Contain("Starter is $15").And.Contain("Pro is $30");

        var rest = await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{first}/reject"), null);

        rest.StatusCode.Should().Be(HttpStatusCode.OK);
        (await rest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().Should().Be("PartiallyAccepted");
        _h.Collab.MarkdownOf(doc, section).Should().Contain("Pro is $30").And.NotContain("Pro is $40");
    }

    [Theory]
    [InlineData("accept", true)]
    [InlineData("reject", false)]
    public async Task Undoing_PutsTheSuggestionBack_ForThePersonWhoResolvedIt(string action, bool accepted)
    {
        var (doc, section, blocks) = await SectionAsync();
        var suggestion = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"), (blocks[2], "Pro is $40"));
        (await PostAsync(_h.Member, $"suggestions/{suggestion}/{action}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = _h.Store.Sections.Single(s => s.Id == section);
        stored.State.Should().Be(accepted ? LiveSectionState.UpToDate : LiveSectionState.KeptAsWritten);

        (await PostAsync(_h.Member, $"suggestions/{suggestion}/undo", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "it names the blocks");
        var undone = await PostAsync(_h.Member, $"suggestions/{suggestion}/undo", new { blocks = new[] { blocks[1], blocks[2] } });

        undone.StatusCode.Should().Be(HttpStatusCode.OK, await undone.Content.ReadAsStringAsync());
        var view = await undone.Content.ReadFromJsonAsync<JsonElement>();
        view.GetProperty("status").GetString().Should().Be("Pending");
        view.GetProperty("resolvedBy").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("blocks").EnumerateArray().Select(b => b.GetString()).Should().BeEquivalentTo(blocks[1], blocks[2]);
        view.GetProperty("edits").EnumerateArray().Select(e => e.GetProperty("status").GetString()).Should().Equal("Pending", "Pending");
        view.GetProperty("edits")[0].GetProperty("blocks").EnumerateArray().Single().GetString().Should().Be(blocks[1]);
        _h.Collab.MarkdownOf(doc, section).Should().NotContain("$15");
        (stored.State, stored.PendingSuggestions).Should().Be((LiveSectionState.ChangesWaiting, 1));

        // It is taken back once; then it is resolved like any other.
        await ExpectProblemAsync(await PostAsync(_h.Member, $"suggestions/{suggestion}/undo", new { blocks = new[] { blocks[1] } }),
            HttpStatusCode.Conflict, "undo-expired");
        (await PostAsync(_h.Member, $"suggestions/{suggestion}/accept")).StatusCode.Should().Be(HttpStatusCode.OK);
        _h.Collab.MarkdownOf(doc, section).Should().Contain("Starter is $15").And.Contain("Pro is $40");
        await ExpectProblemAsync(await PostAsync(_h.Owner, $"suggestions/{suggestion}/undo", new { blocks = new[] { blocks[1] } }),
            HttpStatusCode.Conflict, "undo-expired");
        (await PostAsync(_h.Viewer, $"suggestions/{suggestion}/undo", new { blocks = new[] { blocks[1] } })).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task WhoeverRejects_MaySayWhy_AndAnUndoForgetsIt()
    {
        var (doc, section, blocks) = await SectionAsync();
        var suggestion = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));
        var why = _h.Url($"suggestions/{suggestion}/reason");

        (await _h.As(_h.Member).PutAsJsonAsync(why, new { reason = "Wrong" })).StatusCode.Should().Be(HttpStatusCode.Conflict, "it isn't rejected");
        await PostAsync(_h.Member, $"suggestions/{suggestion}/reject");
        var said = await _h.As(_h.Member).PutAsJsonAsync(why, new { reason = "KeepWording" });
        said.StatusCode.Should().Be(HttpStatusCode.OK, await said.Content.ReadAsStringAsync());
        (await said.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rejectReason").GetString().Should().Be("KeepWording");
        (await _h.As(_h.Viewer).PutAsJsonAsync(why, new { reason = "Wrong" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await PostAsync(_h.Member, $"suggestions/{suggestion}/undo", new { blocks = new[] { blocks[1] } });
        _h.Store.Suggestions.Single().RejectReason.Should().BeNull();
    }

    [Fact]
    public async Task TheReviewPage_ListsWhatWaits_ForPeopleWhoCanEdit()
    {
        var (first, section, blocks) = await SectionAsync();
        var (second, _, others) = await SectionAsync();
        var inFirst = await SuggestAsync(first, section, (blocks[1], "Starter is $15"));

        var page = await GetAsync(_h.Member, "review");
        page.GetProperty("total").GetInt32().Should().Be(1);
        var change = page.GetProperty("changes").EnumerateArray().Single();
        change.GetProperty("suggestion").GetProperty("id").GetGuid().Should().Be(inFirst);
        change.GetProperty("document").GetProperty("id").GetGuid().Should().Be(first);
        change.GetProperty("section").GetProperty("id").GetGuid().Should().Be(section);

        var count = await GetAsync(_h.Member, "review?limit=0");
        (count.GetProperty("total").GetInt32(), count.GetProperty("changes").GetArrayLength()).Should().Be((1, 0));
        (await _h.As(_h.Member).GetAsync(_h.Url("review?limit=101"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _h.As(_h.Viewer).GetAsync(_h.Url("review"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Outsider).GetAsync(_h.Url("review"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AcceptingOneInsertedBlock_AcceptsItsEdit_MarksDependents_AndTheRestCanBeRejected()
    {
        var (doc, section, blocks) = await SectionAsync();
        var reader = await _h.CreateSectionAsync(doc, new { title = "Compare", mode = "Watch", inputs = new[] { new { kind = "Section", sectionId = section } } });
        var dependent = _h.Store.Sections.Single(s => s.Id == reader.GetProperty("id").GetGuid());
        var suggestion = await SuggestAsync(doc, section, ("insert_after", blocks[1], "Team is $50"), ("insert_after", blocks[2], "Scale is $90"));
        dependent.TakePendingInputs();

        var view = (await GetAsync(_h.Member, $"documents/{doc}/suggestions")).EnumerateArray().Single();
        var newBlocks = view.GetProperty("blocks").EnumerateArray().Select(b => b.GetString()!).ToList();
        newBlocks.Should().HaveCount(2).And.NotContain(blocks, "the suggestion holds the blocks it inserted, not its anchors");
        var stored = _h.Store.Suggestions.Single();
        var scale = stored.Edits[1].Blocks.Single();

        var accepted = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"suggestions/{suggestion}/accept"), new { blocks = new[] { scale } });

        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        var body = await accepted.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("status").GetString().Should().Be("Pending");
        body.GetProperty("edits").EnumerateArray().Select(e => e.GetProperty("status").GetString()).Should().Equal("Pending", "Accepted");
        _h.Collab.MarkdownOf(doc, section).Should().Contain("Scale is $90").And.NotContain("Team is $50");
        dependent.InputsChangedBy.Should().Be(TriggerType.UpstreamChange, "accepted content reaches the sections that read it");
        _h.Documents.Documents.Single(d => d.Id == doc).LastEditedByUserId.Should().Be(_h.Member.Id);

        // That block is no longer pending: asking again resolves nothing.
        var again = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"suggestions/{suggestion}/accept"), new { blocks = new[] { scale } });
        await ExpectProblemAsync(again, HttpStatusCode.Conflict, "suggestion-resolved");

        var rest = await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{suggestion}/reject"), null);
        rest.StatusCode.Should().Be(HttpStatusCode.OK);
        (await rest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().Should().Be("PartiallyAccepted");
        _h.Collab.MarkdownOf(doc, section).Should().Contain("Scale is $90").And.NotContain("Team is $50");
        stored.AcceptedBlocks.Should().Equal(scale);
    }

    [Fact]
    public async Task APartialAccept_OfASuggestionWhoseMarksAreGone_IsTheOrphanRule()
    {
        var (doc, section, blocks) = await SectionAsync();
        var reader = await _h.CreateSectionAsync(doc, new { title = "Compare", mode = "Watch", inputs = new[] { new { kind = "Section", sectionId = section } } });
        var dependent = _h.Store.Sections.Single(s => s.Id == reader.GetProperty("id").GetGuid());
        var gone = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));
        dependent.TakePendingInputs();
        _h.Collab.DeleteSuggestionText(doc, gone);

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"suggestions/{gone}/accept"), new { blocks = new[] { blocks[1] } });

        await ExpectProblemAsync(response, HttpStatusCode.Conflict, "suggestion-resolved");
        _h.Store.Suggestions.Single().Status.Should().Be(SuggestionStatus.Orphaned, "nothing of it was ever accepted");
        dependent.InputsChangedAt.Should().BeNull("nothing changed");
    }

    [Fact]
    public async Task ConcurrentPerBlockResolves_EachRecordOnlyTheirOwnBlocks_AndTheLoserStillSucceeds()
    {
        var (doc, section, blocks) = await SectionAsync();
        var reader = await _h.CreateSectionAsync(doc, new { title = "Compare", mode = "Watch", inputs = new[] { new { kind = "Section", sectionId = section } } });
        var dependent = _h.Store.Sections.Single(s => s.Id == reader.GetProperty("id").GetGuid());
        var suggestion = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"), (blocks[2], "Pro is $40"));
        dependent.TakePendingInputs();
        // U2 rejects the Pro line.
        (await _h.As(_h.Owner).PostAsJsonAsync(_h.Url($"suggestions/{suggestion}/reject"), new { blocks = new[] { blocks[2] } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        // U1 accepts the Starter line; collab applies it, then its save meets U2's (xmin).
        var repository = (InMemorySuggestionRepository)_h.Factory.Services.GetRequiredService<Arxtic.Domain.LiveSections.ISuggestionRepository>();
        repository.ConflictOnNextSave = true;

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"suggestions/{suggestion}/accept"), new { blocks = new[] { blocks[1] } });

        response.StatusCode.Should().Be(HttpStatusCode.OK, "the collab service changed the document for this call");
        var stored = _h.Store.Suggestions.Single();
        stored.AcceptedBlocks.Should().Equal(blocks[1]);
        stored.RejectedBlocks.Should().Equal(blocks[2]);
        stored.Status.Should().Be(SuggestionStatus.PartiallyAccepted);
        dependent.InputsChangedBy.Should().Be(TriggerType.UpstreamChange, "its propagation ran");
        _h.Documents.Documents.Single(d => d.Id == doc).LastEditedByUserId.Should().Be(_h.Member.Id);
    }

    [Fact]
    public async Task MarksPutUnderASuggestionsId_OutsideItsBlocks_AreLeftAloneByAccept()
    {
        var (doc, section, blocks) = await SectionAsync();
        var suggestion = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));
        // Someone marks another block, through Yjs, as deleted by the same suggestion.
        _h.Collab.ForgeDelete(doc, suggestion, blocks[2]);

        var response = await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{suggestion}/accept"), null);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().Should().Be("Accepted");
        _h.Collab.Calls.Should().Contain($"resolve {doc} {suggestion} Accept [{blocks[1]}]", "a whole accept names the suggestion's own blocks");
        _h.Collab.MarkdownOf(doc, section).Should().Contain("Starter is $15").And.Contain("Pro is $30", "the forged delete isn't applied");
        var stored = _h.Store.Suggestions.Single();
        stored.AcceptedBlocks.Should().Equal(blocks[1]);
        stored.Blocks.Should().BeEmpty("a block it never held doesn't keep it pending");
    }

    [Fact]
    public async Task RejectAndAcceptAll_AlsoNameOnlyTheSuggestionsOwnBlocks()
    {
        var (doc, section, blocks) = await SectionAsync();
        var rejected = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));
        _h.Collab.ForgeDelete(doc, rejected, blocks[2]);

        (await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{rejected}/reject"), null)).StatusCode.Should().Be(HttpStatusCode.OK);

        _h.Collab.Calls.Should().Contain($"resolve {doc} {rejected} Reject [{blocks[1]}]");
        _h.Store.Suggestions.Single(s => s.Id == rejected).Status.Should().Be(SuggestionStatus.Rejected);

        var accepted = await SuggestAsync(doc, section, (blocks[1], "Starter is $16"));
        _h.Collab.ForgeDelete(doc, accepted, blocks[0]);

        (await _h.As(_h.Member).PostAsync(_h.Url($"sections/{section}/suggestions/accept-all"), null)).StatusCode.Should().Be(HttpStatusCode.OK);

        _h.Collab.Calls.Should().Contain($"resolve {doc} {accepted} Accept [{blocks[1]}]");
        _h.Collab.MarkdownOf(doc, section).Should().Contain("# Pricing").And.Contain("Starter is $16");
        _h.Store.Suggestions.Single(s => s.Id == accepted).Status.Should().Be(SuggestionStatus.Accepted);
    }

    [Fact]
    public async Task APerBlockCall_NeverReachesBlocksTheSuggestionDidntRecord()
    {
        var (doc, section, blocks) = await SectionAsync();
        var suggestion = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));
        _h.Collab.ForgeDelete(doc, suggestion, blocks[2]);

        var forged = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"suggestions/{suggestion}/accept"), new { blocks = new[] { blocks[2] } });
        await ExpectProblemAsync(forged, HttpStatusCode.UnprocessableEntity, "invalid-patch");

        var mixed = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"suggestions/{suggestion}/accept"), new { blocks = new[] { blocks[2], blocks[1] } });

        mixed.StatusCode.Should().Be(HttpStatusCode.OK, await mixed.Content.ReadAsStringAsync());
        _h.Collab.Calls.Should().Contain($"resolve {doc} {suggestion} Accept [{blocks[1]}]");
        _h.Collab.MarkdownOf(doc, section).Should().Contain("Pro is $30");
    }

    [Fact]
    public async Task ASuggestionWhoseOwnTextIsGone_IsOrphaned_EvenWithMarksElsewhere()
    {
        var (doc, section, blocks) = await SectionAsync();
        var suggestion = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));
        _h.Collab.DeleteSuggestionText(doc, suggestion);
        _h.Collab.ForgeDelete(doc, suggestion, blocks[2]);

        var response = await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{suggestion}/accept"), null);

        await ExpectProblemAsync(response, HttpStatusCode.Conflict, "suggestion-resolved");
        _h.Store.Suggestions.Single().Status.Should().Be(SuggestionStatus.Orphaned);
        _h.Collab.MarkdownOf(doc, section).Should().Contain("Pro is $30");
    }

    [Fact]
    public async Task ASuggestionWithNoRecordedBlocks_IsNeverSentToCollab_AndGoesToTheOrphanRule()
    {
        var (doc, section, blocks) = await SectionAsync();
        // Recorded before its patch went out, and the run stopped there: it knows no blocks.
        var unrecorded = Suggestion.ForSectionRun(Guid.NewGuid(), _h.Store.Sections.Single(s => s.Id == section).WorkspaceId, doc, section,
            Guid.NewGuid(), "Pricing", "Prices rose.", [new SuggestionEditDraft(blocks[1], "replace", "Starter is $15", SuggestionEditVerdict.Ok, [], [])],
            DateTime.UtcNow);
        _h.Store.Suggestions.Add(unrecorded);
        // Marks a client put under its ID aren't its own: collab, which needs blocks, would resolve nothing of them.
        _h.Collab.ForgeDelete(doc, unrecorded.Id, blocks[1]);

        var response = await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{unrecorded.Id}/accept"), null);

        await ExpectProblemAsync(response, HttpStatusCode.Conflict, "suggestion-resolved");
        _h.Collab.Calls.Should().NotContain(c => c.StartsWith("resolve ", StringComparison.Ordinal));
        _h.Store.Suggestions.Single(s => s.Id == unrecorded.Id).Status.Should().Be(SuggestionStatus.Orphaned);
        _h.Collab.MarkdownOf(doc, section).Should().Contain("Starter is $12");
    }

    [Fact]
    public async Task BlocksThatDontHoldTheSuggestion_Are422_AndBadInputIs400()
    {
        var (doc, section, blocks) = await SectionAsync();
        var suggestion = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));

        var elsewhere = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"suggestions/{suggestion}/accept"), new { blocks = new[] { blocks[0] } });
        await ExpectProblemAsync(elsewhere, HttpStatusCode.UnprocessableEntity, "invalid-patch");

        var empty = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"suggestions/{suggestion}/accept"), new { blocks = new[] { " " } });
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _h.Store.Suggestions.Single().IsPending.Should().BeTrue();
    }

    [Fact]
    public async Task Viewers_SeeNoPendingSuggestions_AndCantResolve_AndOtherWorkspacesFindNothing()
    {
        var (doc, section, blocks) = await SectionAsync();
        var suggestion = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));

        (await GetAsync(_h.Viewer, $"documents/{doc}/suggestions")).GetArrayLength().Should().Be(0, "Viewers see the document without pending suggestions");
        (await _h.As(_h.Viewer).PostAsync(_h.Url($"suggestions/{suggestion}/accept"), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Viewer).PostAsync(_h.Url($"sections/{section}/suggestions/accept-all"), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await _h.As(_h.Outsider).PostAsync(_h.Url($"suggestions/{suggestion}/accept", _h.Other), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Outsider).GetAsync(_h.Url($"documents/{doc}/suggestions", _h.Other))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Outsider).PostAsync(_h.Url($"suggestions/{suggestion}/accept"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "non-members get 404 for every workspace route");
        _h.Store.Suggestions.Single().IsPending.Should().BeTrue();

        // Once resolved, Viewers see it.
        (await _h.As(_h.Owner).PostAsync(_h.Url($"suggestions/{suggestion}/reject"), null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetAsync(_h.Viewer, $"documents/{doc}/suggestions")).GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task AViewer_AsksForAReview_AndThePeopleResponsibleHearOnce()
    {
        var (doc, section, blocks) = await SectionAsync();
        async Task<HttpStatusCode> AskAsync(User who) =>
            (await _h.As(who).PostAsync(_h.Url($"documents/{doc}/review-request"), null)).StatusCode;

        (await AskAsync(_h.Viewer)).Should().Be(HttpStatusCode.Conflict, "nothing waits");
        var waiting = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));
        (await AskAsync(_h.Viewer)).Should().Be(HttpStatusCode.NoContent);
        (await AskAsync(_h.Viewer)).Should().Be(HttpStatusCode.NoContent);
        (await AskAsync(_h.Outsider)).Should().Be(HttpStatusCode.NotFound);

        var asked = _h.Notifications.Notifications.Where(n => n.Kind == NotificationKind.ReviewRequested).Should().ContainSingle("an unread one is refreshed").Subject;
        asked.UserId.Should().Be(_h.Member.Id);
        asked.Title.Should().EndWith("asks for a review of Competitor brief");
        var listed = (await _h.As(_h.Member).GetFromJsonAsync<JsonElement>("/api/notifications?kind=ReviewRequested")).GetProperty("items")
            .EnumerateArray().Single();
        listed.GetProperty("url").GetString().Should().EndWith($"/d/{doc}?panel=changes");

        (await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{waiting}/accept"), null)).StatusCode.Should().Be(HttpStatusCode.OK);
        asked.ReadAt.Should().NotBeNull("nothing waits any more");
    }

    [Fact]
    public async Task AcceptAll_AcceptsTheSectionsSuggestions_AndOneWhoseTextIsGone_IsOrphaned()
    {
        var (doc, section, blocks) = await SectionAsync();
        var kept = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));

        var all = await _h.As(_h.Member).PostAsync(_h.Url($"sections/{section}/suggestions/accept-all"), null);

        all.StatusCode.Should().Be(HttpStatusCode.OK);
        var resolved = (await all.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Should().ContainSingle().Subject;
        (resolved.GetProperty("id").GetGuid(), resolved.GetProperty("status").GetString()).Should().Be((kept, "Accepted"));

        var gone = await SuggestAsync(doc, section, (blocks[2], "Pro is $40"));
        _h.Collab.DeleteSuggestionText(doc, gone);

        var orphan = await _h.As(_h.Member).PostAsync(_h.Url($"suggestions/{gone}/accept"), null);

        await ExpectProblemAsync(orphan, HttpStatusCode.Conflict, "suggestion-resolved");
        _h.Store.Suggestions.Single(s => s.Id == gone).Status.Should().Be(SuggestionStatus.Orphaned);
        _h.Store.Sections.Single(s => s.Id == section).PendingSuggestions.Should().Be(0);
        _h.Collab.MarkdownOf(doc, section).Should().Contain("Pro is $30");
    }

    [Fact]
    public async Task ASuggestionWhoseTextPeopleDeleted_IsOrphanedByTheSweep_OnceTheStoredDocumentHasCaughtUp()
    {
        var (doc, section, blocks) = await SectionAsync();
        var gone = await SuggestAsync(doc, section, (blocks[1], "Starter is $15"));
        _h.Collab.DeleteSuggestionText(doc, gone); // stored at once: within the margin, it may just be a lagging projection

        await SweepOrphansAsync();
        _h.Store.Suggestions.Single().IsPending.Should().BeTrue();

        _h.Collab.Time = new ManualTimeProvider(DateTimeOffset.UtcNow + SuggestionOrphanSweep.Margin + TimeSpan.FromSeconds(5));
        _h.Collab.Edit(doc, blocks[2], "Pro is $30."); // the collab service stores the document again
        await SweepOrphansAsync();

        _h.Store.Suggestions.Single().Status.Should().Be(SuggestionStatus.Orphaned);
        _h.Store.Sections.Single(s => s.Id == section).PendingSuggestions.Should().Be(0);
        (await GetAsync(_h.Member, $"documents/{doc}/suggestions?status=Pending")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task KeepAsItIs_OnAStaleSection_LeavesTheText_AndNothingAsksForAReview()
    {
        var (_, id, _) = await SectionAsync();
        var section = _h.Store.Sections.Single(s => s.Id == id);
        section.MarkStale("Acme pricing changed.", "hash", DateTime.UtcNow);

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.As(_h.Viewer).PostAsync(_h.Url($"sections/{id}/keep"), null)).StatusCode);
        var kept = await _h.As(_h.Member).PostAsync(_h.Url($"sections/{id}/keep"), null);

        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        Assert.Equal((null, null), (section.StaleReason, section.LastChangedAt));
        Assert.NotNull(section.KeptAt);
        Assert.Equal(0, (await GetAsync(_h.Member, "needs-review")).GetArrayLength());
    }

    [Fact]
    public async Task NeedsReview_ListsDocumentsWithWaitingChangesOrStaleSections()
    {
        var (waiting, section, blocks) = await SectionAsync();
        await SuggestAsync(waiting, section, (blocks[1], "Starter is $15"));
        var (stale, watched, _) = await SectionAsync();
        _h.Store.Sections.Single(s => s.Id == watched).MarkStale("Acme pricing changed.", "hash", DateTime.UtcNow);
        await SectionAsync();

        var list = await GetAsync(_h.Member, "needs-review");

        (await GetAsync(_h.Viewer, "needs-review")).GetArrayLength().Should().Be(0, "a viewer can't act on either");
        list.EnumerateArray().Select(d => d.GetProperty("id").GetGuid()).Should().BeEquivalentTo([waiting, stale]);
        var entry = list.EnumerateArray().Single(d => d.GetProperty("id").GetGuid() == waiting);
        entry.GetProperty("changesWaiting").GetInt32().Should().Be(1);
        list.EnumerateArray().Single(d => d.GetProperty("id").GetGuid() == stale).GetProperty("staleSections").GetInt32().Should().Be(1);
        (await GetAsync(_h.Outsider, "needs-review", _h.Other)).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task TheJobStream_OfASectionRun_SaysWhatTheRunDid()
    {
        var (document, section, _) = await SectionAsync();
        async Task<UpdateJob> FinishedAsync(string phase, SectionRunStatus status, string? message, Guid? suggestionId)
        {
            var job = new UpdateJob(JobKind.RunSection, section, TriggerType.Manual, DateTime.UtcNow, _h.Member.Id);
            _h.Jobs.Jobs.Add(job);
            job.Claim("test");
            job.SetPhase(phase);
            job.MarkDone();
            var run = new SectionRun(section, job.Id, TriggerType.Manual, DateTime.UtcNow);
            run.Complete(status, DateTime.UtcNow, message);
            if (suggestionId is { } id)
                run.AttachSuggestion(id);
            _h.Runs.Runs.Add(run);
            return job;
        }
        var nothing = await FinishedAsync(Arxtic.Application.Pipeline.JobPhases.NoChange, SectionRunStatus.NoChange, "The inputs haven't changed.", null);
        var failed = await FinishedAsync(Arxtic.Application.Pipeline.JobPhases.Failed, SectionRunStatus.Failed, "The section changed while it was updated, twice.", null);
        var suggestion = Guid.NewGuid();
        var made = await FinishedAsync(Arxtic.Application.Pipeline.JobPhases.Applying, SectionRunStatus.Succeeded, null, suggestion);

        var first = await (await _h.As(_h.Viewer).GetAsync($"/api/jobs/{nothing.Id}/stream")).Content.ReadAsStringAsync();
        var second = await (await _h.As(_h.Member).GetAsync($"/api/jobs/{made.Id}/stream")).Content.ReadAsStringAsync();

        first.Should().Contain("event: no_change");
        var data = JsonDocument.Parse(first.Split('\n').First(l => l.StartsWith("data: ", StringComparison.Ordinal))[6..]).RootElement;
        data.GetProperty("kind").GetString().Should().Be("RunSection");
        data.GetProperty("sectionId").GetGuid().Should().Be(section);
        data.GetProperty("runId").GetGuid().Should().Be(_h.Runs.Runs.Single(r => r.JobId == nothing.Id).Id);
        data.GetProperty("message").GetString().Should().Be("The inputs haven't changed.");
        second.Should().Contain("event: succeeded").And.Contain(suggestion.ToString());
        (await (await _h.As(_h.Member).GetAsync($"/api/jobs/{failed.Id}/stream")).Content.ReadAsStringAsync())
            .Should().Contain("event: failed", "a run that ended Failed without throwing").And.NotContain("event: succeeded");
        (await _h.As(_h.Outsider).GetAsync($"/api/jobs/{made.Id}/stream")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await _h.Documents.GetByIdAsync(document))!.SetRestricted(true);
        (await _h.As(_h.Viewer).GetAsync($"/api/jobs/{made.Id}/stream")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the document isn't shared with them");
    }

    // ---- helpers ----

    /// <summary>A document ("# Pricing", "Starter is $12", "Pro is $30") with a section wrapping all three blocks.</summary>
    private async Task<(Guid Document, Guid Section, IReadOnlyList<string> Blocks)> SectionAsync()
    {
        var doc = await _h.CreateDocumentAsync();
        var blocks = _h.Collab.BlockIds(doc);
        var section = await _h.CreateSectionAsync(doc, new { title = "Pricing", placement = new { wrapBlocks = blocks } });
        return (doc, section.GetProperty("id").GetGuid(), blocks);
    }

    /// <summary>A run's suggestion, made by the real applier as a run would: replaces each block with its Markdown.</summary>
    private Task<Guid> SuggestAsync(Guid documentId, Guid sectionId, params (string Block, string Markdown)[] edits) =>
        SuggestAsync(documentId, sectionId, edits.Select(e => ("replace", e.Block, e.Markdown)).ToArray());

    private async Task<Guid> SuggestAsync(Guid documentId, Guid sectionId, params (string Op, string Block, string Markdown)[] edits)
    {
        await using var scope = _h.Factory.Services.CreateAsyncScope();
        var applier = scope.ServiceProvider.GetRequiredService<SectionPatchApplier>();
        var section = _h.Store.Sections.Single(s => s.Id == sectionId);
        var document = _h.Documents.Documents.Single(d => d.Id == documentId);
        var projection = await _h.Collab.GetProjectionAsync(documentId);
        var hashes = projection.BlocksOf(sectionId).ToDictionary(b => b.Id, b => b.Hash, StringComparer.Ordinal);
        var citation = new SuggestionCitation(null, null, null, "Pricing page", "Starter costs $15", "https://example.com/pricing", null, Verified: true);
        var planned = edits.Select(e => new PlannedEdit(
            new CollabPatchEdit(e.Op, e.Block, e.Markdown, e.Op == "replace" ? hashes[e.Block] : null),
            new SuggestionEditDraft(e.Block, e.Op, e.Markdown, SuggestionEditVerdict.Ok, [], [citation]),
            Direct: false)).ToList();

        // Not a supersede of the section's older suggestions: each test says which ones it wants pending.
        var applied = await applier.ApplyAsync(section, document, Guid.NewGuid(), "Prices rose.", projection, planned, default);
        section.SetPendingSuggestions(_h.Store.Suggestions.Count(s => s.SectionId == sectionId && s.IsPending));
        return applied.Pending!.Id;
    }

    private async Task SweepOrphansAsync()
    {
        await using var scope = _h.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetServices<Arxtic.Application.Worker.IScheduledSweep>().OfType<SuggestionOrphanSweep>().Single().SweepAsync(default);
    }

    private async Task<JsonElement> GetAsync(Arxtic.Domain.Users.User user, string path, Arxtic.Domain.Workspaces.Workspace? workspace = null)
    {
        var response = await _h.As(user).GetAsync(_h.Url(path, workspace));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private Task<HttpResponseMessage> PostAsync(Arxtic.Domain.Users.User user, string path, object? body = null) =>
        _h.As(user).PostAsync(_h.Url(path), body is null ? null : JsonContent.Create(body));

    private static async Task ExpectProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().EndWith(type);
    }
}
