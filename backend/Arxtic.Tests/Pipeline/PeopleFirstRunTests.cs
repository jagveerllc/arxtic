using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.Pipeline.Runs;
using Arxtic.Application.Pipeline.Sweeps;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Arxtic.Tests.Pipeline.PipelineHarness;

namespace Arxtic.Tests.Pipeline;

/// <summary>
/// The rules for section runs beside other authors (CONTRACTS C25.1–C25.3, C20.5): a run supersedes only its own
/// section's suggestions; a run blocked only by people's suggestions ends Skipped and runs again once they're resolved;
/// and direct patches can't remove more than the threshold of a section since a person last reviewed it.
/// </summary>
public sealed class PeopleFirstRunTests : IAsyncLifetime
{
    private readonly PipelineHarness _h = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _h.DisposeAsync();

    // ---- supersede by ID (C25.1) ----

    [Fact]
    public async Task ARun_SupersedesOnlyItsSectionsOwnSuggestions_NeverAPersonsTheAssistantsOrAnAgents()
    {
        var source = _h.AddSource("Starter costs $15 per month.");
        var section = _h.AddSection(["Starter costs $12 per month.", "Pro costs $30 per month.", "Team costs $45 per month.", "Scale costs $90 per month."],
            reads: source);
        var blocks = _h.Blocks(section).ToArray();
        _h.Ai.Then(Patch("Starter rose.", Replace(blocks[0], "Starter costs $15 per month.", "Starter costs $15 per month")));
        await _h.RunAsync(section);
        var own = _h.SuggestionsOf(section).Single(s => s.IsPending);
        var person = await PersonSuggestsAsync(section, blocks[1], "Pro costs $33 per month.");
        var agent = OtherAuthor(section, SuggestionAuthorKind.Agent, blocks[2], "Team costs $48 per month.");
        var assistant = OtherAuthor(section, SuggestionAuthorKind.Assistant, blocks[3], "Scale costs $95 per month.");

        _h.ChangeSource(source, "Starter costs $16 per month.");
        _h.Ai.Then(Patch("Starter rose again.", Replace(blocks[0], "Starter costs $16 per month.", "Starter costs $16 per month")));
        await _h.RunAsync(section);

        var request = _h.Collab.Patches.Last().Request;
        request.SupersedeIds.Should().Equal([own.Id], "only the section's own earlier suggestion is listed");
        own.Status.Should().Be(SuggestionStatus.Superseded);
        var inDocument = _h.Collab.ProjectionOf(section.DocumentId).Suggestions.Select(s => s.Id).ToList();
        foreach (var other in new[] { person, agent, assistant })
        {
            other.Status.Should().Be(SuggestionStatus.Pending, $"a {other.AuthorKind} suggestion is never superseded");
            inDocument.Should().Contain(other.Id);
        }
        _h.SuggestionsOf(section).Where(s => s.AuthorKind == SuggestionAuthorKind.Section).Should().ContainSingle(s => s.IsPending);
    }

    [Fact]
    public async Task APatchWhoseAnswerWasLost_MarksSupersededOnlyTheSuggestionsItListed()
    {
        var source = _h.AddSource("Starter costs $15 per month.");
        var section = _h.AddSection(["Starter costs $12 per month.", "Pro costs $30 per month."], reads: source);
        var blocks = _h.Blocks(section).ToArray();
        _h.Ai.Then(Patch("Starter rose.", Replace(blocks[0], "Starter costs $15 per month.", "Starter costs $15 per month")));
        await _h.RunAsync(section);
        var own = _h.SuggestionsOf(section).Single(s => s.IsPending);
        var agent = OtherAuthor(section, SuggestionAuthorKind.Agent, blocks[1], "Pro costs $33 per month.");
        _h.Collab.DeleteSuggestionText(section.DocumentId, agent.Id);

        _h.ChangeSource(source, "Starter costs $16 per month.");
        _h.Ai.Then(Patch("Starter rose again.", Replace(blocks[0], "Starter costs $16 per month.", "Starter costs $16 per month")));
        _h.Collab.AppliedButUnstoredNext = true;
        await _h.RunAsync(section);

        own.Status.Should().Be(SuggestionStatus.Superseded);
        agent.Status.Should().Be(SuggestionStatus.Pending, "it wasn't asked to go, whatever the document shows; the orphan rule settles it");
    }

    // ---- Skipped while people's suggestions wait (C20.5 rule 3) ----

    [Fact]
    public async Task ARunBlockedOnlyByAPersonsSuggestion_IsSkipped_NotFailing_AndRunsAgainOnceItIsResolved()
    {
        var source = _h.AddSource("Starter costs $12 per month.");
        var section = _h.AddSection(["Starter costs $12 per month.", "Pro costs $30 per month."], reads: source);
        var blocks = _h.Blocks(section).ToArray();
        _h.Ai.Then(NoPatch);
        await _h.RunAsync(section);
        var hash = section.LastInputsHash;
        hash.Should().NotBeNull();
        var person = await PersonSuggestsAsync(section, blocks[0], "Starter costs $14 per month.");

        _h.ChangeSource(source, "Starter costs $15 per month.");
        _h.Ai.Then(Patch("Starter rose.", Replace(blocks[0], "Starter costs $15 per month.", "Starter costs $15 per month")));
        var job = await _h.RunAsync(section, TriggerType.SourceChange, _h.Owner.Id);

        (job.Status, job.Phase, job.AttemptCount).Should().Be((UpdateJobStatus.Done, "skipped", 1), "it isn't retried: people's words win");
        var run = _h.LastRun(section);
        (run.Status, run.Error).Should().Be((SectionRunStatus.Skipped, "Waiting for 1 suggestion in this section to be reviewed."));
        section.LastInputsHash.Should().Be(hash, "the inputs it read still wait to be written");
        (section.LastError, section.State).Should().Be((null, LiveSectionState.UpdateDue));
        _h.Notifications.Notifications.Should().NotContain(n => n.Kind == NotificationKind.SectionFailing);
        section.WaitingForPeople.Should().BeTrue();
        (section.InputsChangedBy, section.InputsChangedByUserId).Should().Be((TriggerType.SourceChange, _h.Owner.Id), "its change is kept, with its requester");
        section.DueAt.Should().BeNull("the rhythm doesn't run it again while the person's suggestion waits");
        _h.SuggestionsOf(section).Should().NotContain(s => s.IsPending, "nothing of the run went in");
        person.Status.Should().Be(SuggestionStatus.Pending);

        await ResolveAsync(section, person, accept: false);

        person.Status.Should().Be(SuggestionStatus.Rejected);
        section.WaitingForPeople.Should().BeFalse();
        section.DueAt.Should().BeBefore(DateTime.UtcNow.AddMinutes(10), "resolving the last one marks the section again");
        section.InputsChangedByUserId.Should().Be(_h.Owner.Id);
        var dueAt = section.DueAt;
        await ResolveOtherAsync(section);
        section.DueAt.Should().Be(dueAt, "it is marked once");

        _h.Ai.Then(Patch("Starter rose.", Replace(blocks[0], "Starter costs $15 per month.", "Starter costs $15 per month")));
        await _h.RunAsync(section);

        _h.Ai.SectionCalls.Should().Be(3, "the inputs hash wasn't saved, so the run after the resolve asks the model again");
        _h.SuggestionsOf(section).Should().ContainSingle(s => s.IsPending);
        section.LastInputsHash.Should().NotBe(hash);
    }

    [Fact]
    public async Task TwoPeoplesSuggestions_AreCounted_AndTheSectionWaitsForTheLastOfThem()
    {
        var source = _h.AddSource("Starter costs $15 per month.\nPro costs $35 per month.");
        var section = _h.AddSection(["Starter costs $12 per month.", "Pro costs $30 per month.", "Team costs $45 per month."], reads: source);
        var blocks = _h.Blocks(section).ToArray();
        var first = await PersonSuggestsAsync(section, blocks[0], "Starter costs $14 per month.");
        var second = await PersonSuggestsAsync(section, blocks[1], "Pro costs $33 per month.");
        _h.Ai.Then(Patch("Prices rose.",
            Replace(blocks[0], "Starter costs $15 per month.", "Starter costs $15 per month"),
            Replace(blocks[1], "Pro costs $35 per month.", "Pro costs $35 per month")));

        await _h.RunAsync(section);

        _h.LastRun(section).Error.Should().Be("Waiting for 2 suggestions in this section to be reviewed.");
        await ResolveAsync(section, first, accept: true);
        section.WaitingForPeople.Should().BeTrue("another person's suggestion still holds a block");
        await ResolveAsync(section, second, accept: false);
        section.WaitingForPeople.Should().BeFalse();
        section.DueAt.Should().NotBeNull();
    }

    [Fact]
    public async Task ARunBlockedByAPersonAndByAnEdit_IsntWaitingForPeople_AndIsTriedAgain()
    {
        var source = _h.AddSource("Starter costs $15 per month.\nPro costs $35 per month.");
        var section = _h.AddSection(["Starter costs $12 per month.", "Pro costs $30 per month."], reads: source);
        var blocks = _h.Blocks(section).ToArray();
        await PersonSuggestsAsync(section, blocks[0], "Starter costs $14 per month.");
        _h.Ai.Then(Patch("Prices rose.",
            Replace(blocks[0], "Starter costs $15 per month.", "Starter costs $15 per month"),
            Replace(blocks[1], "Pro costs $35 per month.", "Pro costs $35 per month")));
        _h.Collab.BeforePatch = id =>
        {
            _h.Collab.BeforePatch = null;
            _h.Collab.Edit(id, blocks[1], "Pro costs $31 per month.");
        };

        var job = await _h.RunAsync(section);

        _h.LastRun(section).Status.Should().Be(SectionRunStatus.Failed, "a block someone changed meanwhile is the old rule: read again");
        job.Status.Should().Be(UpdateJobStatus.Queued, "it is tried again");
        section.WaitingForPeople.Should().BeFalse();
    }

    [Fact]
    public async Task APersonsSuggestionWhoseTextIsDeleted_LetsTheWaitingSectionRun()
    {
        var source = _h.AddSource("Starter costs $15 per month.");
        var section = _h.AddSection(["Starter costs $12 per month.", "Pro costs $30 per month."], reads: source);
        var blocks = _h.Blocks(section).ToArray();
        var person = await PersonSuggestsAsync(section, blocks[0], "Starter costs $14 per month.", DateTime.UtcNow.AddMinutes(-5));
        _h.Ai.Then(Patch("Starter rose.", Replace(blocks[0], "Starter costs $15 per month.", "Starter costs $15 per month")));
        await _h.RunAsync(section);
        section.WaitingForPeople.Should().BeTrue();

        _h.Collab.DeleteSuggestionText(section.DocumentId, person.Id);
        await new SuggestionOrphanSweep(_h.Get<ISuggestionRepository>(), _h.Get<SuggestionResolver>(), _h.Get<SectionReviews>(), _h.Get<IDocumentRepository>(),
            TimeProvider.System, NullLogger<SuggestionOrphanSweep>.Instance).SweepAsync(default);

        person.Status.Should().Be(SuggestionStatus.Orphaned);
        section.WaitingForPeople.Should().BeFalse();
        section.DueAt.Should().NotBeNull();
    }

    // ---- the cumulative deletion ledger (C25.3) ----

    private static readonly string[] Names =
    [
        "Alpha", "Bravo", "Charlie", "Delta", "Echo", "Foxtrot", "Golf", "Hotel", "India", "Juliett",
        "Kilo", "Lima", "Mike", "November", "Oscar", "Papa", "Quebec", "Romeo", "Sierra", "Tango"
    ];

    [Fact]
    public async Task ThreeRunsEachRemoving30Percent_TheSecondBecomesASuggestion_AndAnAcceptStartsTheLedgerAgain()
    {
        var source = _h.AddSource("The plan list.");
        var section = _h.AddSection(Names.Select(n => $"{n} plan is offered.").ToList(), changes: ChangesMode.ApplyAutomatically, reads: source);
        var blocks = _h.Blocks(section).ToArray();

        // 6 of 20 blocks (24 of 80 words): applied directly, with the threshold; the ledger starts.
        await DeletingRunAsync(section, source, blocks[..6]);
        _h.Collab.Patches.Last().Request.Should().Match<Arxtic.Application.Documents.Collab.CollabPatchRequest>(r =>
            r.Mode == Arxtic.Application.Documents.Collab.CollabPatchMode.Direct && r.MaxDeletionShare == 0.4);
        _h.Collab.BlockIds(section.DocumentId, section.Id).Should().HaveCount(14);
        Ledger(section).Should().Be((80, 24));

        // 4 of 14 (16 of 56, under the threshold on its own): 40% of 80 is 32 and 24 are gone, so it may remove 8 of 56.
        await DeletingRunAsync(section, source, blocks[6..10]);
        var patches = _h.Collab.Patches.Select(p => p.Request).ToList();
        patches[^2].Mode.Should().Be(Arxtic.Application.Documents.Collab.CollabPatchMode.Direct);
        patches[^2].MaxDeletionShare.Should().BeApproximately(8.0 / 56, 1e-9);
        patches[^1].Mode.Should().Be(Arxtic.Application.Documents.Collab.CollabPatchMode.Suggest, "the collab service refused it, so it is sent as a suggestion");
        var second = _h.SuggestionsOf(section).Single(s => s.IsPending);
        second.Edits.Should().OnlyContain(e => e.Verdict == SuggestionEditVerdict.Flagged && e.Reasons.Contains(EditReasons.CumulativeDeletion));
        _h.Collab.BlockIds(section.DocumentId, section.Id).Should().HaveCount(14, "nothing of it was applied");
        Ledger(section).Should().Be((80, 24), "a refused patch removed nothing");

        // The third: the same, until a person reviews the section.
        await DeletingRunAsync(section, source, blocks[10..14]);
        var third = _h.SuggestionsOf(section).Single(s => s.IsPending);
        third.Edits.Should().OnlyContain(e => e.Reasons.Contains(EditReasons.CumulativeDeletion));
        second.Status.Should().Be(SuggestionStatus.Superseded);

        await ResolveAsync(section, third, accept: true);
        _h.Ledgers.Ledgers.Should().NotContainKey(section.Id, "accepting is a review");
        _h.Collab.BlockIds(section.DocumentId, section.Id).Should().HaveCount(10);

        // After the review, 3 of 10 (30%) goes in directly again; the ledger starts from the section as it is now.
        await DeletingRunAsync(section, source, blocks[14..17]);
        _h.Collab.Patches.Last().Request.Should().Match<Arxtic.Application.Documents.Collab.CollabPatchRequest>(r =>
            r.Mode == Arxtic.Application.Documents.Collab.CollabPatchMode.Direct && r.MaxDeletionShare == 0.4);
        _h.Collab.BlockIds(section.DocumentId, section.Id).Should().HaveCount(7);
        Ledger(section).Should().Be((40, 12));
    }

    [Fact]
    public async Task AsLongAsASectionsDirectPatchesStayUnderTheThreshold_TheyGoIn()
    {
        var source = _h.AddSource("The plan list.");
        var section = _h.AddSection(Names.Select(n => $"{n} plan is offered.").ToList(), changes: ChangesMode.ApplyAutomatically, reads: source);
        var blocks = _h.Blocks(section).ToArray();

        await DeletingRunAsync(section, source, blocks[..4]);
        await DeletingRunAsync(section, source, blocks[4..8]);

        _h.Collab.BlockIds(section.DocumentId, section.Id).Should().HaveCount(12, "16 + 16 of 80 words is exactly 40%");
        Ledger(section).Should().Be((80, 32));
        _h.Collab.Patches.Last().Request.MaxDeletionShare.Should().BeApproximately(16.0 / 64, 1e-9);
    }

    [Fact]
    public async Task ABlockAPersonChangedDuringTheRun_IsAReview_AndTheLedgerStartsFromTheSectionBeforeThePatch()
    {
        var source = _h.AddSource("The plan list.");
        var section = _h.AddSection(Names[..10].Select(n => $"{n} plan is offered.").ToList(), changes: ChangesMode.ApplyAutomatically, reads: source);
        var blocks = _h.Blocks(section).ToArray();
        await DeletingRunAsync(section, source, blocks[..3]);
        Ledger(section).Should().Be((40, 12));

        _h.Ai.Then(Patch("Retired one, renamed one.",
            Delete(blocks[3], "These plans were retired: four."),
            Replace(blocks[4], "Echo plan is offered widely.", "These plans were retired: four.")));
        _h.ChangeSource(source, "These plans were retired: four.");
        _h.Collab.BeforePatch = id =>
        {
            _h.Collab.BeforePatch = null;
            _h.Collab.Edit(id, blocks[4], "Echo plan is offered to students only.");
        };
        await _h.RunAsync(section);

        // 7 blocks of 4 words, one of them now 7 words long: 31 before the patch, of which the delete removed 4.
        Ledger(section).Should().Be((31, 4), "a person's edit found by the guardrail counts as a review");
    }

    // ---- helpers ----

    private (int Baseline, int Deleted) Ledger(LiveSection section) =>
        _h.Ledgers.Ledgers.TryGetValue(section.Id, out var ledger) ? (ledger.BaselineWords, ledger.DeletedWords) : (-1, -1);

    private static class EditReasons
    {
        public const string CumulativeDeletion = Arxtic.Application.Ai.Sections.EditReason.CumulativeDeletion;
    }

    private int _deletingRuns;

    /// <summary>A run (after a source change) whose model deletes <paramref name="blocks"/>, citing the change.</summary>
    private async Task DeletingRunAsync(LiveSection section, Arxtic.Domain.Sources.Source source, IReadOnlyList<string> blocks)
    {
        var quote = $"Retired in round {++_deletingRuns}: {blocks.Count} plans.";
        _h.ChangeSource(source, quote);
        _h.Ai.Then(Patch("Plans retired.", blocks.Select(b => Delete(b, quote)).ToArray()));
        await _h.RunAsync(section);
    }

    /// <summary>A person's suggestion replacing a block's text (marks the collab service sanctioned), followed as the API does.</summary>
    private async Task<Suggestion> PersonSuggestsAsync(LiveSection section, string block, string markdown, DateTime? at = null)
    {
        var document = _h.DocumentOf(section);
        var person = Suggestion.ForPerson(Guid.NewGuid(), _h.Workspace.Id, document.Id, _h.Owner.Id, "Olivia", at ?? DateTime.UtcNow);
        _h.Store.Suggestions.Add(person);
        _h.Collab.SuggestAsPerson(document.Id, person.Id, "replace", block, markdown);
        await _h.Get<PersonSuggestions>().FollowAsync(document, [person], _h.Collab.ProjectionOf(document.Id), notify: false, default);
        return person;
    }

    /// <summary>
    /// A suggestion in the section from another author (an agent or the assistant), with its marks in the
    /// document. Made as a section run's and given its author by reflection: their factories come with the tool layer.
    /// </summary>
    private Suggestion OtherAuthor(LiveSection section, SuggestionAuthorKind kind, string block, string markdown)
    {
        var suggestion = Suggestion.ForSectionRun(Guid.NewGuid(), _h.Workspace.Id, section.DocumentId, section.Id, Guid.NewGuid(), section.Title, "Other",
            [new SuggestionEditDraft(block, "replace", markdown, SuggestionEditVerdict.Ok, [], [])], DateTime.UtcNow);
        typeof(Suggestion).GetProperty(nameof(Suggestion.AuthorKind))!.SetValue(suggestion, kind);
        _h.Store.Suggestions.Add(suggestion);
        _h.Collab.SuggestAsPerson(section.DocumentId, suggestion.Id, "replace", block, markdown);
        return suggestion;
    }

    private async Task ResolveAsync(LiveSection section, Suggestion suggestion, bool accept)
    {
        var document = _h.DocumentOf(section);
        var before = _h.Collab.ProjectionOf(document.Id);
        if (suggestion.AuthorKind == SuggestionAuthorKind.Person)
            await _h.Get<PersonSuggestions>().FollowAsync(document, [suggestion], before, notify: false, default);
        await _h.Get<SuggestionResolver>().ResolveAsync(_h.Owner, document, suggestion, accept, blocks: null, default, before);
    }

    /// <summary>Another person's suggestion elsewhere in the document, made and resolved.</summary>
    private async Task ResolveOtherAsync(LiveSection section)
    {
        var top = _h.Collab.BlockIds(section.DocumentId)[0];
        var document = _h.DocumentOf(section);
        var other = Suggestion.ForPerson(Guid.NewGuid(), _h.Workspace.Id, document.Id, _h.Owner.Id, "Olivia", DateTime.UtcNow);
        _h.Store.Suggestions.Add(other);
        _h.Collab.SuggestAsPerson(document.Id, other.Id, "replace", top, "# Competitor brief, 2027");
        await ResolveAsync(section, other, accept: false);
    }
}
