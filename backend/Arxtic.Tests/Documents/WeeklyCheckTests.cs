using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Reviews;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Tests.Assistant;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Arxtic.Tests.Assistant.AssistantApiHarness;

namespace Arxtic.Tests.Documents;

/// <summary>
/// Weekly checks (CONTRACTS C12.3): the assistant's check of a whole document that nobody asked for, its corrections as
/// one suggestion under nobody's name, what people rejected before left alone, and when the sweep queues one. Which
/// document is due is <see cref="PostgresDocumentReviewTests"/>'.
/// </summary>
public sealed class WeeklyCheckTests : IAsyncLifetime
{
    private readonly AssistantApiHarness _h = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task RunAsync(Guid document)
    {
        await using var scope = _h.Live.Factory.Services.CreateAsyncScope();
        var job = new UpdateJob(JobKind.CheckDocument, document, TriggerType.Schedule, DateTime.UtcNow);
        await scope.ServiceProvider.GetServices<IJobHandler>().Single(h => h.CanRun(job)).RunAsync(job, default);
    }

    /// <summary>The model reads the document and the source, and answers with one correction per block.</summary>
    private void Corrects(params (string Block, string Markdown, string Quote)[] edits) =>
        _h.Ai.Then(Tool("read_document")).Then(Tool("list_sources")).Then(Tool("read_source", new { sourceId = "s1" })).Then(new
        {
            kind = "edits",
            summary = "Starter costs $15 now.",
            edits = edits.Select(e => new { op = "replace", block = e.Block, markdown = e.Markdown, citations = new[] { new { source = "s1", quote = e.Quote } } })
        });

    [Fact]
    public async Task ACheck_SuggestsItsCorrections_TellsThePeopleResponsible_AndChargesTheOwner()
    {
        var document = await _h.DocumentAsync();
        var blocks = _h.Collab.BlockIds(document);
        _h.SourceSaying("Starter costs $15 per month.");
        Corrects((blocks[1], "Starter is $15", "Starter costs $15 per month"));

        await RunAsync(document);

        var suggestion = _h.Live.Store.Suggestions.Should().ContainSingle().Subject;
        (suggestion.AuthorKind, suggestion.AuthorUserId, suggestion.AuthorName, suggestion.IsPending)
            .Should().Be((SuggestionAuthorKind.Agent, null, "Weekly check", true));
        suggestion.Edits.Single().Reasons.Should().BeEmpty();
        var told = _h.Live.Notifications.Notifications.Should().ContainSingle().Subject;
        (told.UserId, told.Kind, told.Title, told.ActorUserId).Should().Be((_h.Owner.Id, NotificationKind.ChangesWaiting, "Weekly check suggested changes", null));
        _h.Runs.Runs.Should().BeEmpty("nobody asked, so it isn't in anyone's conversation");
        _h.Usage.Reserved.Should().HaveCount(4).And.OnlyContain(r => r.AccountSub == _h.Owner.Sub);
        _h.Live.Factory.ModelCalls.Calls.Should().ContainSingle().Which.Key.Caller.Should().Be(ModelCaller.LiveSections);
    }

    [Fact]
    public async Task WhatALiveSectionSays_IsLeftToIt()
    {
        var document = await _h.DocumentAsync();
        var blocks = _h.Collab.BlockIds(document);
        await _h.Tools.SectionAsync(document, [blocks[1]]);
        _h.SourceSaying("Starter costs $15 per month.");
        Corrects((blocks[1], "Starter is $15", "Starter costs $15 per month"));

        await RunAsync(document);

        _h.Live.Store.Suggestions.Should().BeEmpty();
    }

    [Fact]
    public async Task ACorrectionSomeoneRejected_IsMadeAgainOnlyOnceTheSourceSaysSomethingElse()
    {
        var document = await _h.DocumentAsync();
        var blocks = _h.Collab.BlockIds(document);
        var source = _h.SourceSaying("Starter costs $15 per month.");
        Corrects((blocks[1], "Starter is $15", "Starter costs $15 per month"));
        await RunAsync(document);
        var rejected = _h.Live.Store.Suggestions.Single();
        (await _h.As(_h.Owner).PostAsync(_h.Live.Url($"suggestions/{rejected.Id}/reject"), null)).EnsureSuccessStatusCode();

        Corrects((blocks[1], "Starter costs $15 a month", "Starter costs $15 per month"));
        await RunAsync(document);
        _h.Live.Store.Suggestions.Should().ContainSingle("the source still says what was rejected");

        _h.Live.Snapshots.Snapshots.Add(Arxtic.Domain.Sources.SourceSnapshot.Succeeded(
            source.Id, DateTime.UtcNow.AddMinutes(1), "Starter costs $18 per month.", "other", null, null, null, null));
        Corrects((blocks[1], "Starter is $18", "Starter costs $18 per month"));
        await RunAsync(document);
        _h.Live.Store.Suggestions.Should().HaveCount(2);
    }

    [Fact]
    public async Task AFailedCheck_SaysWhy_AndADocumentInTheTrashIsLeftAlone()
    {
        var document = await _h.DocumentAsync();
        _h.Usage.Refuse = true;
        (await FluentActions.Awaiting(() => RunAsync(document)).Should().ThrowAsync<JobFailedException>()).WithMessage("There is no usage left.*");

        (await _h.As(_h.Owner).DeleteAsync(_h.Live.Url($"documents/{document}"))).EnsureSuccessStatusCode();
        await RunAsync(document);
        _h.Ai.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task TheSweep_QueuesWhatIsDue_WhileThePlanHasAi()
    {
        var document = await _h.DocumentAsync();
        var reviews = new InMemoryDocumentReviewRepository();
        reviews.ChecksDue.Add(new DocumentCheckCandidate(document, _h.Tools.Acme.Id));

        async Task SweepAsync()
        {
            await using var scope = _h.Live.Factory.Services.CreateAsyncScope();
            await ActivatorUtilities.CreateInstance<WeeklyCheckSweep>(scope.ServiceProvider, reviews).SweepAsync(default);
        }

        await SweepAsync();
        var job = _h.Live.Jobs.Jobs.Where(j => j.Kind == JobKind.CheckDocument).Should().ContainSingle().Subject;
        (job.TargetId, job.Trigger).Should().Be((document, TriggerType.Schedule));

        TestWorkspaces.SetPlan(_h.Tools.Acme, TestWorkspaces.Without("ai"));
        _h.Live.Jobs.Jobs.Clear();
        await SweepAsync();
        _h.Live.Jobs.Jobs.Should().BeEmpty();
    }

    [Fact]
    public async Task TheReviewDialog_SaysWhenTheDocumentWasLastChecked()
    {
        var document = await _h.DocumentAsync();
        var review = _h.Live.Url($"documents/{document}/review");
        (await _h.As(_h.Viewer).GetFromJsonAsync<JsonElement>(review)).GetProperty("checkedAt").ValueKind.Should().Be(JsonValueKind.Null);

        var job = new UpdateJob(JobKind.CheckDocument, document, TriggerType.Schedule, DateTime.UtcNow);
        job.Claim("worker");
        job.MarkDone();
        _h.Live.Jobs.Jobs.Add(job);
        (await _h.As(_h.Viewer).GetFromJsonAsync<JsonElement>(review)).GetProperty("checkedAt").GetDateTime().Should().Be(job.CompletedAtUtc!.Value);
    }
}
