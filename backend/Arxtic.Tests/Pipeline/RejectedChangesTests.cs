using Arxtic.Application.Authorization;
using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Xunit;
using static Arxtic.Tests.Pipeline.PipelineHarness;

namespace Arxtic.Tests.Pipeline;

/// <summary>
/// What people rejected stays rejected until the fact behind it changes in the source (CONTRACTS C11), and what a
/// section's notifications say goes away once it is no longer true, for everyone.
/// </summary>
public sealed class RejectedChangesTests : IAsyncLifetime
{
    private const string Written = "Starter is $12.";
    private const string Suggested = "Starter is $15.";
    private const string Fact = "Starter costs $15 per month";

    private readonly PipelineHarness _h = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private Task ResolveAsync(LiveSection section, bool accept) =>
        _h.Get<SuggestionResolver>().ResolveAsync(
            _h.Owner, _h.DocumentOf(section), _h.SuggestionsOf(section).Single(s => s.IsPending), accept, blocks: null, default);

    /// <summary>A section whose first suggestion, that Starter is $15 now, was rejected.</summary>
    private async Task<(LiveSection Section, Arxtic.Domain.Sources.Source Source, string Block)> RejectedAsync()
    {
        var source = _h.AddSource($"{Fact}.\nPro costs $30 per month.");
        var section = _h.AddSection([Written], reads: source);
        var block = _h.Blocks(section)[0];
        _h.Ai.Then(Patch("Starter rose.", Replace(block, Suggested, Fact)));
        await _h.RunAsync(section);
        Assert.Null(section.LastChangedAt);
        await ResolveAsync(section, accept: false);
        return (section, source, block);
    }

    [Fact]
    public async Task ARejectedChange_IsNotSuggestedAgain_WhileTheSourceSaysTheSame_HoweverItIsWorded()
    {
        var (section, source, block) = await RejectedAsync();
        Assert.Equal(LiveSectionState.KeptAsWritten, section.State);

        _h.ChangeSource(source, $"{Fact}.\nPro costs $35 per month.");
        _h.Ai.Then(Patch("Starter rose.", Replace(block, "The Starter plan costs $15 a month.", Fact)));
        await _h.RunAsync(section);

        Assert.Single(_h.SuggestionsOf(section));
        var run = _h.LastRun(section);
        Assert.Equal((SectionRunStatus.NoChange, "The change it found was rejected before, and the source still says the same."), (run.Status, run.Error));
        Assert.Equal(LiveSectionState.KeptAsWritten, section.State);
        var prompt = _h.Ai.Requests[^1].Prompt;
        Assert.Contains($"<rejected block=\"{block}\">", prompt);
        Assert.Contains(Fact, prompt[prompt.IndexOf("<rejected", StringComparison.Ordinal)..]);
        Assert.Contains(Suggested, prompt);

        // Once someone says why, the next run is told.
        _h.SuggestionsOf(section).Single().Explain(RejectReason.SourceWrong);
        _h.ChangeSource(source, $"{Fact}.\nPro costs $40 per month.");
        _h.Ai.Then(Patch("Nothing to change."));
        await _h.RunAsync(section);
        Assert.Contains($"<rejected block=\"{block}\" because=\"the source is wrong about this\">", _h.Ai.Requests[^1].Prompt);
    }

    [Fact]
    public async Task OnceTheFactChanges_TheSectionIsSuggestedAnUpdateAgain()
    {
        var (section, source, block) = await RejectedAsync();

        _h.ChangeSource(source, "Starter costs $18 per month.\nPro costs $30 per month.");
        _h.Ai.Then(Patch("Starter rose again.", Replace(block, "Starter is $18.", "Starter costs $18 per month")));
        await _h.RunAsync(section);

        Assert.Equal(LiveSectionState.ChangesWaiting, section.State);
        Assert.Null(section.KeptAt);
        Assert.DoesNotContain("<rejected", _h.Ai.Requests[^1].Prompt);

        await ResolveAsync(section, accept: true);
        Assert.Equal(LiveSectionState.UpToDate, section.State);
        Assert.NotNull(section.LastChangedAt);
    }

    [Fact]
    public async Task ANewFactForTheSameBlock_IsStillSuggested()
    {
        var (section, source, block) = await RejectedAsync();

        _h.ChangeSource(source, $"{Fact}.\nStarter now includes 5 seats.");
        _h.Ai.Then(Patch("Starter includes seats.",
            Replace(block, "Starter is $12, with 5 seats.", Fact, "Starter now includes 5 seats")));
        await _h.RunAsync(section);

        Assert.Equal(LiveSectionState.ChangesWaiting, section.State);
    }

    [Fact]
    public async Task ChangesWaiting_GoesToTheDocumentsOwner_AndIsReadForEveryone_OnceTheChangeIsRejected()
    {
        var bob = new User("user|bob", "Bob", "bob@example.com");
        _h.Users.Users.Add(bob);
        _h.Workspaces.Members.Add(new WorkspaceMember(_h.Workspace.Id, bob.Id, WorkspaceRole.Member));
        var source = _h.AddSource($"{Fact}.");
        var section = _h.AddSection([Written], reads: source);
        var review = new DocumentReview(section.DocumentId, _h.Workspace.Id, DateTime.UtcNow);
        review.Assign(bob.Id, intervalDays: null, DateTime.UtcNow);
        await _h.Get<IDocumentReviewRepository>().AddAsync(review);
        _h.Ai.Then(Patch("Starter rose.", Replace(_h.Blocks(section)[0], Suggested, Fact)));

        await _h.RunAsync(section);

        var told = Assert.Single(_h.Notifications.Notifications);
        Assert.Equal((bob.Id, NotificationKind.ChangesWaiting, null), (told.UserId, told.Kind, told.ReadAt));
        await ResolveAsync(section, accept: false);
        Assert.NotNull(told.ReadAt);
    }

    [Fact]
    public async Task WhenNobodyWhoMadeItCanEdit_TheWorkspacesAdminsAreTold()
    {
        var section = _h.AddSection([Written], reads: _h.AddSource($"{Fact}."));
        var ada = new User("user|ada", "Ada", "ada@example.com");
        _h.Users.Users.Add(ada);
        _h.Workspaces.Members.RemoveAll(m => m.UserId == _h.Owner.Id);
        _h.Workspaces.Members.Add(new WorkspaceMember(_h.Workspace.Id, ada.Id, WorkspaceRole.Admin));
        _h.Ai.Then(Patch("Starter rose.", Replace(_h.Blocks(section)[0], Suggested, Fact)));

        await _h.RunAsync(section, by: ada.Id);

        Assert.Equal(ada.Id, Assert.Single(_h.Notifications.Notifications).UserId);
    }

    [Fact]
    public async Task ASourceNobodyCanRead_IsToldOncePerDocument_AndTheNoticeIsReadOnceItReadsAgain()
    {
        var source = _h.AddSource($"{Fact}.");
        var section = _h.AddSection([Written], reads: source);
        var second = new LiveSection(section.DocumentId, section.WorkspaceId, "Compare", null, LiveSectionMode.Watch, ChangesMode.AskFirst,
            SectionRhythm.OnChange(), AddPosition.Top, _h.Owner.Id, DateTime.UtcNow, placedAt: DateTime.UtcNow);
        second.SetInputs([new SectionInputSpec(SectionInputKind.Source, source.Id)], DateTime.UtcNow);
        _h.Store.Sections.Add(second);
        source.RecordCheck(DateTime.UtcNow, "There is nothing at the source's address any more (404).", changed: false, TimeSpan.FromDays(1));
        source.RecordCheck(DateTime.UtcNow, "There is nothing at the source's address any more (404).", changed: false, TimeSpan.FromDays(1));

        await _h.Get<SectionNotifier>().ReadabilityChangedAsync(source, default);

        var told = Assert.Single(_h.Notifications.Notifications);
        Assert.Equal((_h.Owner.Id, NotificationKind.SourceUnreadable, "Pricing page can't be read"), (told.UserId, told.Kind, told.Title));
        Assert.Contains($"\"{section.Title}\", \"Compare\" can't be checked. There is nothing at the source's address", told.Body);
        source.RecordCheck(DateTime.UtcNow, error: null, changed: false, TimeSpan.FromDays(1));
        await _h.Get<SectionNotifier>().ReadabilityChangedAsync(source, default);
        Assert.NotNull(told.ReadAt);
    }
}
