using System.Text.Json;
using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Pipeline.Sweeps;
using Arxtic.Application.Tools;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Tools;

/// <summary>
/// The edit tools (CONTRACTS C26.2, C26.3) through the fake collab service: proposals in section and document scope,
/// direct edits and their guardrails, conflicts, attribution, and new documents.
/// </summary>
public sealed class EditToolsTests : IAsyncLifetime
{
    private ToolsHarness _t = null!;

    public Task InitializeAsync()
    {
        _t = new ToolsHarness();
        EditProposer.RetryDelay = TimeSpan.Zero;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _t.DisposeAsync();

    /// <summary>"# Pricing", "Intro words here", then a section of "Starter is $12" and "Pro is $30", then "Outro words here".</summary>
    private async Task<(Guid Document, Guid Section, IReadOnlyList<string> Blocks, string Node)> DocumentWithSectionAsync()
    {
        var document = await _t.DocumentAsync("# Pricing\nIntro words here\nStarter is $12\nPro is $30\nOutro words here");
        var blocks = _t.Collab.BlockIds(document);
        var section = await _t.SectionAsync(document, [blocks[2], blocks[3]]);
        var node = _t.Collab.ProjectionOf(document).Section(section)!.Block;
        return (document, section, blocks, node);
    }

    private static string Hash(string markdown) => Fakes.LiveCollabClient.Hash(markdown);

    private Source SourceSaying(string text)
    {
        var source = _t.Live.AddSource();
        _t.Live.Snapshots.Snapshots.Add(SourceSnapshot.Succeeded(source.Id, DateTime.UtcNow, text, "hash", null, null, null, null));
        return source;
    }

    [Fact]
    public async Task ProposeEdits_InASection_IsOneAgentSuggestion_WithVerifiedCitations_AndTheSectionWaits()
    {
        var (document, section, blocks, _) = await DocumentWithSectionAsync();
        var source = SourceSaying("Pricing\nStarter costs $15 a month now.");

        var result = await _t.CallAsync(_t.Member, "propose_edits", new
        {
            documentId = document,
            sectionId = section,
            summary = "Starter went up",
            edits = new object[]
            {
                new { op = "replace", block = blocks[2], markdown = "Starter is $15", baseHash = Hash("Starter is $12"),
                      citations = new[] { new { sourceId = source.Id, quote = "Starter costs $15 a month" } } }
            }
        });

        var json = result.Structured;
        var id = json.GetProperty("suggestionId").GetGuid();
        json.GetProperty("applied").EnumerateArray().Select(a => a.GetInt32()).Should().Equal(0);
        json.GetProperty("flagged").GetArrayLength().Should().Be(0);
        var stored = _t.Live.Store.Suggestions.Single(s => s.Id == id);
        stored.AuthorKind.Should().Be(SuggestionAuthorKind.Agent);
        stored.AuthorUserId.Should().Be(_t.Member.Id);
        stored.AuthorName.Should().Be("Claude (Max's agent)");
        stored.SectionId.Should().Be(section);
        stored.IsPending.Should().BeTrue();
        stored.Edits.Single().Citations.Single().Verified.Should().BeTrue();
        _t.Live.Store.Sections.Single(s => s.Id == section).PendingSuggestions.Should().Be(1, "the section shows its changes waiting");
        var (_, request) = _t.Collab.Patches.Last();
        (request.SectionId, request.Mode, request.SupersedeIds).Should().Be((section, CollabPatchMode.Suggest, (IReadOnlyList<Guid>?)null));

        // Attribution: the suggestion is the agent's, by name, wherever it's listed.
        var listed = await _t.CallAsync(_t.Owner, "list_suggestions", new { documentId = document });
        listed.Structured.GetProperty("suggestions")[0].GetProperty("author").GetProperty("name").GetString().Should().Be("Claude (Max's agent)");
        listed.Structured.GetProperty("suggestions")[0].GetProperty("author").GetProperty("kind").GetString().Should().Be("Agent");
    }

    [Fact]
    public async Task ProposeEdits_InDocumentScope_EditsOnlyBlocksOutsideSections_AndMayInsertNextToOne()
    {
        var (document, _, blocks, node) = await DocumentWithSectionAsync();

        var result = await _t.CallAsync(_t.Member, "propose_edits", new
        {
            documentId = document,
            summary = "Tidy the intro",
            edits = new object[]
            {
                new { op = "replace", block = blocks[1], markdown = "Intro words, revised", baseHash = Hash("Intro words here") },
                new { op = "insert_after", block = node, markdown = "After the section" },
                new { op = "replace", block = node, markdown = "Gone", baseHash = "x" },
                new { op = "replace", block = blocks[2], markdown = "Starter is $12, still", baseHash = Hash("Starter is $12") }
            }
        });

        var json = result.Structured;
        json.GetProperty("applied").EnumerateArray().Select(a => a.GetInt32()).Should().Equal(0, 1);
        json.GetProperty("dropped").EnumerateArray().Select(d => (d.GetProperty("edit").GetInt32(), d.GetProperty("reason").GetString()))
            .Should().Equal((2, "SectionNode"), (3, "OutsideScope"));
        var (_, request) = _t.Collab.Patches.Last();
        request.SectionId.Should().BeNull("document scope (C3)");
        request.SupersedeIds.Should().BeNull("agents never supersede");
        var stored = _t.Live.Store.Suggestions.Single(s => s.Id == json.GetProperty("suggestionId").GetGuid());
        stored.SectionId.Should().BeNull();
        stored.Edits.Should().HaveCount(2);
    }

    private List<Notification> ChangesWaiting() =>
        _t.Live.Notifications.Notifications.Where(n => n.Kind == NotificationKind.ChangesWaiting).ToList();

    [Fact]
    public async Task AnAgentsSuggestion_NotifiesChangesWaiting_AsASectionRunDoes_InASectionAndOutside()
    {
        // The Owner made the document, the Member the section; the Member's agent suggests.
        var (document, section, blocks, _) = await DocumentWithSectionAsync();
        await _t.CallAsync(_t.Member, "propose_edits", new
        {
            documentId = document, sectionId = section, summary = "Starter went up",
            edits = new[] { new { op = "replace", block = blocks[2], markdown = "Starter is $15", baseHash = Hash("Starter is $12") } }
        });

        // In a section: the section's notification, to its creator and the document's, one unread per section.
        var inSection = ChangesWaiting();
        inSection.Select(n => n.UserId).Should().BeEquivalentTo([_t.Member.Id, _t.Owner.Id], "the section's creator and the document's, the token's person included");
        inSection.Should().OnlyContain(n => n.SectionId == section && n.SuggestionId == null && n.DocumentId == document);
        (inSection[0].Title, inSection[0].Body).Should().Be(("Claude (Max's agent) suggested changes to Pricing", "Starter went up"));
        await _t.CallAsync(_t.Member, "propose_edits", new
        {
            documentId = document, sectionId = section, summary = "Pro went up",
            edits = new[] { new { op = "replace", block = blocks[3], markdown = "Pro is $35", baseHash = Hash("Pro is $30") } }
        });
        ChangesWaiting().Should().HaveCount(2, "a newer suggestion refreshes the unread one, as a newer run's does");
        ChangesWaiting().Should().OnlyContain(n => n.Body.Contains("Pro went up"));

        // Outside live sections: to the document's creator, about that suggestion.
        var outside = await _t.CallAsync(_t.Member, "propose_edits", new
        {
            documentId = document, summary = "Tidy the intro",
            edits = new[] { new { op = "replace", block = blocks[1], markdown = "Intro, revised", baseHash = Hash("Intro words here") } }
        });
        var suggestionId = outside.Structured.GetProperty("suggestionId").GetGuid();
        var told = ChangesWaiting().Where(n => n.SuggestionId == suggestionId).Should().ContainSingle().Subject;
        (told.UserId, told.SectionId, told.ActorUserId).Should().Be((_t.Owner.Id, (Guid?)null, (Guid?)_t.Member.Id));
        (told.Title, told.Body).Should().Be(("Claude (Max's agent) suggested changes", "Tidy the intro"));

        // The document's creator is told about their own agent's suggestion: the agent worked on its own.
        var own = await _t.CallAsync(_t.Owner, "propose_edits", new
        {
            documentId = document, summary = "Outro",
            edits = new[] { new { op = "replace", block = blocks[4], markdown = "Outro, revised", baseHash = Hash("Outro words here") } }
        });
        ChangesWaiting().Should().ContainSingle(n => n.SuggestionId == own.Structured.GetProperty("suggestionId").GetGuid())
            .Which.UserId.Should().Be(_t.Owner.Id);
    }

    [Fact]
    public async Task AnAgentsChangesWaiting_InASection_RecordsItsPersonAsActor_AndEachRefreshTheirOwn()
    {
        // The Owner made the document, the Member the section; the Member's agent suggests. Both are told (the Member too,
        // about their own agent), and both notifications record the Member as their actor: the text names the Member's
        // agent, and erasing the Member's account takes what records them.
        var (document, section, blocks, _) = await DocumentWithSectionAsync();
        await _t.CallAsync(_t.Member, "propose_edits", new
        {
            documentId = document, sectionId = section, summary = "Starter went up",
            edits = new[] { new { op = "replace", block = blocks[2], markdown = "Starter is $15", baseHash = Hash("Starter is $12") } }
        });
        ChangesWaiting().Select(n => (n.UserId, n.ActorUserId)).Should().BeEquivalentTo(
            [(_t.Member.Id, (Guid?)_t.Member.Id), (_t.Owner.Id, (Guid?)_t.Member.Id)]);

        // The section's own run refreshes them: its words name nobody, and the actor goes with the words.
        await using (var scope = _t.Live.Factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<SectionNotifier>().ChangesWaitingAsync(
                _t.Live.Store.Sections.Single(s => s.Id == section), (await _t.Live.Documents.GetByIdAsync(document))!,
                "Prices changed", CancellationToken.None);
        ChangesWaiting().Should().HaveCount(2).And.OnlyContain(n => n.ActorUserId == null && n.Body == "Prices changed");

        // Another person's agent refreshes them with its words, and its person.
        await _t.CallAsync(_t.Admin, "propose_edits", new
        {
            documentId = document, sectionId = section, summary = "Pro went up",
            edits = new[] { new { op = "replace", block = blocks[3], markdown = "Pro is $35", baseHash = Hash("Pro is $30") } }
        });
        ChangesWaiting().Should().HaveCount(2).And.OnlyContain(n =>
            n.ActorUserId == _t.Admin.Id && n.Title == "Claude (Ada's agent) suggested changes to Pricing" && n.Body == "Pro went up");
    }

    [Fact]
    public async Task AnAgentsDirectEdits_NotifyNobody_UnlessTheyWereSuggestedInstead()
    {
        var document = await _t.DocumentAsync("# Notes\nOne two three four five six seven eight nine ten\nEleven twelve");
        var blocks = _t.Collab.BlockIds(document);

        var direct = await _t.CallAsync(_t.Member, "apply_edits", new
        {
            documentId = document, summary = "Shorter",
            edits = new[] { new { op = "replace", block = blocks[2], markdown = "Eleven", baseHash = Hash("Eleven twelve") } }
        });
        direct.Structured.GetProperty("suggestedInstead").GetBoolean().Should().BeFalse();
        ChangesWaiting().Should().BeEmpty("nothing waits for review");

        var instead = await _t.CallAsync(_t.Member, "apply_edits", new
        {
            documentId = document, summary = "Remove the notes",
            edits = new[] { new { op = "delete", block = blocks[1], baseHash = Hash("One two three four five six seven eight nine ten") } }
        });
        instead.Structured.GetProperty("suggestedInstead").GetBoolean().Should().BeTrue();
        ChangesWaiting().Should().ContainSingle().Which.SuggestionId.Should().Be(instead.Structured.GetProperty("suggestionId").GetGuid());
    }

    [Theory]
    [InlineData("the last try timed out")]
    [InlineData("the caller stopped waiting")]
    public async Task AProposalWhoseAnswerIsLost_AfterItWentIn_KeepsItsBlocks_SoAPersonCanStillResolveIt(string exit)
    {
        var (document, section, blocks, _) = await DocumentWithSectionAsync();
        using var stop = new CancellationTokenSource();
        if (exit == "the last try timed out")
        {
            // The first try goes in and answers 503 (applied, not stored); the next two time out.
            _t.Collab.AppliedButUnstoredNext = true;
            _t.Collab.BeforePatch = _ => _t.Collab.FailAlways["Patch"] = new CollabUnavailableException("The collab service didn't answer in time.");
        }
        else
        {
            // The assistant's Stop, its deadline or an MCP client gone: the patch goes in, its answer is never awaited.
            _t.Collab.BeforePatch = _ =>
            {
                stop.Cancel();
                _t.Collab.AnswerLostNext = new OperationCanceledException(stop.Token);
            };
        }

        var call = () => _t.CallAsync(_t.Caller(_t.Member), "propose_edits", new
        {
            documentId = document, sectionId = section, summary = "Starter went up",
            edits = new[] { new { op = "replace", block = blocks[2], markdown = "Starter is $12 a month", baseHash = Hash("Starter is $12") } }
        }, stop.Token);
        if (exit == "the last try timed out")
            (await call.Should().ThrowAsync<ToolException>()).Which.Code.Should().Be(ToolErrors.CollabUnavailable);
        else
            await call.Should().ThrowAsync<OperationCanceledException>();
        _t.Collab.FailAlways.Clear();
        _t.Collab.BeforePatch = null;

        // What went in was read back from the document: the suggestion holds its block, so it can be reviewed.
        var stored = _t.Live.Store.Suggestions.Should().ContainSingle(s => s.AuthorKind == SuggestionAuthorKind.Agent).Subject;
        stored.IsPending.Should().BeTrue();
        stored.KnownBlocks().Should().Contain(blocks[2]);
        _t.Collab.ProjectionOf(document).Suggestions.Should().ContainSingle(p => p.Id == stored.Id);
        var accepted = await _t.CallAsync(_t.Owner, "accept_suggestion", new { suggestionId = stored.Id });
        accepted.Structured.GetProperty("status").GetString().Should().Be("Accepted");
        _t.Collab.MarkdownOf(document, section).Should().Be("Starter is $12 a month\nPro is $30");
        _t.Collab.ProjectionOf(document).Suggestions.Should().BeEmpty("its marks are gone with the accept");
    }

    [Fact]
    public async Task AProposalWhoseAnswerIsLost_AndWhoseDocumentCouldntBeReadThen_IsSettledByTheSweep()
    {
        var (document, section, blocks, _) = await DocumentWithSectionAsync();
        using var stop = new CancellationTokenSource();
        _t.Collab.BeforePatch = _ =>
        {
            stop.Cancel();
            _t.Collab.AnswerLostNext = new OperationCanceledException(stop.Token);
            _t.Collab.FailAlways["GetProjection"] = new CollabUnavailableException("The collab service didn't answer in time.");
        };

        var call = () => _t.CallAsync(_t.Caller(_t.Member), "propose_edits", new
        {
            documentId = document, sectionId = section, summary = "Starter went up",
            edits = new[] { new { op = "replace", block = blocks[2], markdown = "Starter is $12 a month", baseHash = Hash("Starter is $12") } }
        }, stop.Token);
        await call.Should().ThrowAsync<OperationCanceledException>();
        _t.Collab.FailAlways.Clear();
        _t.Collab.BeforePatch = null;
        var stored = _t.Live.Store.Suggestions.Should().ContainSingle(s => s.AuthorKind == SuggestionAuthorKind.Agent).Subject;
        stored.Blocks.Should().BeEmpty("the document couldn't be read to settle it");

        // Once the document is stored well after the suggestion, the sweep records the blocks it shows it in.
        _t.Collab.Time = new ManualTimeProvider(DateTimeOffset.UtcNow + SuggestionOrphanSweep.Margin + TimeSpan.FromSeconds(5));
        _t.Collab.Edit(document, blocks[0], "Pricing, updated");
        await using (var scope = _t.Live.Factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetServices<Arxtic.Application.Worker.IScheduledSweep>().OfType<SuggestionOrphanSweep>().Single()
                .SweepAsync(default);

        stored.IsPending.Should().BeTrue();
        stored.KnownBlocks().Should().Contain(blocks[2]);
        _t.Live.Store.Sections.Single(s => s.Id == section).PendingSuggestions.Should().Be(1);
        var accepted = await _t.CallAsync(_t.Owner, "accept_suggestion", new { suggestionId = stored.Id });
        accepted.Structured.GetProperty("status").GetString().Should().Be("Accepted");
    }

    [Fact]
    public async Task ApplyEdits_WhoseAnswerIsLost_StillCountTowardTheLedger()
    {
        var lines = Enumerable.Range(0, 10).Select(i => $"Line {i} has six plain words here").ToList();
        var document = await _t.DocumentAsync(string.Join("\n", lines));
        var current = _t.Collab.ProjectionOf(document).Blocks.Where(b => b.SectionId is null).Take(2).ToList();
        using var stop = new CancellationTokenSource();
        _t.Collab.BeforePatch = _ =>
        {
            stop.Cancel();
            _t.Collab.AnswerLostNext = new OperationCanceledException(stop.Token);
        };

        var call = () => _t.CallAsync(_t.Caller(_t.Member), "apply_edits", new
        {
            documentId = document, summary = "Trim",
            edits = current.Select(b => new { op = "delete", block = b.Id, baseHash = b.Hash }).ToArray()
        }, stop.Token);
        await call.Should().ThrowAsync<OperationCanceledException>();
        _t.Collab.BeforePatch = null;

        _t.Collab.ProjectionOf(document).Blocks.Should().HaveCount(8, "the edits went in");
        _t.Live.DocumentLedgers.Ledgers[document].Should().Match<Arxtic.Domain.Pipeline.DocumentDeletionLedger>(
            l => l.BaselineWords == 70 && l.DeletedWords == 14, "measured from the document, as the lost answer would have said");
    }

    [Fact]
    public async Task AProposalTheCollabServiceNeverTook_LeavesNoSuggestionBehind()
    {
        var (document, section, blocks, _) = await DocumentWithSectionAsync();
        _t.Collab.FailAlways["Patch"] = new CollabUnavailableException("The collab service didn't answer in time.");

        await _t.RefusedAsync(_t.Member, "propose_edits", new
        {
            documentId = document, sectionId = section, summary = "Starter went up",
            edits = new[] { new { op = "replace", block = blocks[2], markdown = "Starter is $15", baseHash = Hash("Starter is $12") } }
        }, ToolErrors.CollabUnavailable);

        _t.Live.Store.Suggestions.Should().NotContain(s => s.AuthorKind == SuggestionAuthorKind.Agent, "the document doesn't hold it");
        ChangesWaiting().Should().BeEmpty();
    }

    [Fact]
    public async Task ProposeEdits_ReportsConflicts_AndAPendingSuggestionIsNeverSuperseded()
    {
        var (document, section, blocks, _) = await DocumentWithSectionAsync();
        var run = await _t.SectionSuggestionAsync(document, section, ("replace", blocks[2], "Starter is $13"));

        var result = await _t.CallAsync(_t.Member, "propose_edits", new
        {
            documentId = document,
            sectionId = section,
            summary = "Two edits",
            edits = new object[]
            {
                new { op = "replace", block = blocks[2], markdown = "Starter is $12 a month", baseHash = Hash("Starter is $12") },
                new { op = "replace", block = blocks[3], markdown = "Pro is $30 a month", baseHash = "stale" }
            }
        });

        var json = result.Structured;
        json.GetProperty("suggestionId").ValueKind.Should().Be(JsonValueKind.Null, "nothing reached the document");
        json.GetProperty("applied").GetArrayLength().Should().Be(0);
        json.GetProperty("conflicts").EnumerateArray().Select(c => (c.GetProperty("edit").GetInt32(), c.GetProperty("reason").GetString()))
            .Should().Equal((0, "pending-suggestion"), (1, "hash-mismatch"));
        _t.Live.Store.Suggestions.Should().ContainSingle().Which.Id.Should().Be(run, "the run's suggestion stays, and no empty one is kept");
        _t.Live.Store.Suggestions.Single().IsPending.Should().BeTrue();
    }

    [Fact]
    public async Task ApplyEdits_ChangesTheDocumentDirectly_BetweenVersions()
    {
        var (document, _, blocks, _) = await DocumentWithSectionAsync();

        var result = await _t.CallAsync(_t.Member, "apply_edits", new
        {
            documentId = document,
            summary = "Reword the intro",
            edits = new[] { new { op = "replace", block = blocks[1], markdown = "Intro words here and more", baseHash = Hash("Intro words here") } }
        });

        var json = result.Structured;
        json.GetProperty("suggestedInstead").GetBoolean().Should().BeFalse();
        json.GetProperty("versions").GetProperty("after").GetProperty("number").GetInt32().Should().BeGreaterThan(0);
        _t.Collab.ProjectionOf(document).Blocks[1].Markdown.Should().Be("Intro words here and more");
        var stored = _t.Live.Store.Suggestions.Single(s => s.Id == json.GetProperty("suggestionId").GetGuid());
        (stored.Status, stored.Direct, stored.AuthorName).Should().Be((SuggestionStatus.Accepted, true, "Claude (Max's agent)"));
        _t.Collab.Patches.Last().Request.Mode.Should().Be(CollabPatchMode.Direct);
        _t.Collab.Patches.Last().Request.MaxDeletionShare.Should().Be(0.4);
    }

    [Fact]
    public async Task ApplyEdits_WithAFlaggedEdit_IsSuggestedInstead()
    {
        var (document, section, blocks, _) = await DocumentWithSectionAsync();

        var result = await _t.CallAsync(_t.Member, "apply_edits", new
        {
            documentId = document,
            sectionId = section,
            summary = "Starter went up",
            edits = new[] { new { op = "replace", block = blocks[2], markdown = "Starter is $99", baseHash = Hash("Starter is $12") } }
        });

        var json = result.Structured;
        json.GetProperty("suggestedInstead").GetBoolean().Should().BeTrue();
        json.GetProperty("flagged")[0].GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Contain("UnsupportedNumber");
        json.GetProperty("versions").ValueKind.Should().Be(JsonValueKind.Null);
        _t.Collab.Patches.Should().OnlyContain(p => p.Request.Mode == CollabPatchMode.Suggest);
        _t.Live.Store.Suggestions.Single(s => s.AuthorKind == SuggestionAuthorKind.Agent).IsPending.Should().BeTrue();
        _t.Collab.MarkdownOf(document, section).Should().Contain("Starter is $12", "nothing changed without review");
    }

    [Fact]
    public async Task ApplyEdits_ALargeDeletion_IsSuggestedInstead()
    {
        var document = await _t.DocumentAsync("# Notes\nOne two three four five six seven eight nine ten\nEleven twelve");
        var blocks = _t.Collab.BlockIds(document);

        var result = await _t.CallAsync(_t.Member, "apply_edits", new
        {
            documentId = document,
            summary = "Remove the notes",
            edits = new[] { new { op = "delete", block = blocks[1], baseHash = Hash("One two three four five six seven eight nine ten") } }
        });

        result.Structured.GetProperty("suggestedInstead").GetBoolean().Should().BeTrue();
        result.Structured.GetProperty("flagged")[0].GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Contain("LargeDeletion");
        _t.Collab.ProjectionOf(document).Blocks.Should().HaveCount(3, "the deletion waits for review");
    }

    [Fact]
    public async Task ApplyEdits_InASection_CountTowardItsDeletionLedger_SoChippingAwayBecomesASuggestion()
    {
        var lines = Enumerable.Range(0, 10).Select(i => $"Line {i} has six plain words here").ToList();
        var document = await _t.DocumentAsync(string.Join("\n", lines));
        var section = await _t.SectionAsync(document);

        async Task<JsonElement> DeleteTwoAsync()
        {
            var current = _t.Collab.ProjectionOf(document).BlocksOf(section);
            var result = await _t.CallAsync(_t.Member, "apply_edits", new
            {
                documentId = document,
                sectionId = section,
                summary = "Trim",
                edits = current.Take(2).Select(b => new { op = "delete", block = b.Id, baseHash = b.Hash }).ToArray()
            });
            return result.Structured;
        }

        (await DeleteTwoAsync()).GetProperty("suggestedInstead").GetBoolean().Should().BeFalse("20% of the section");
        (await DeleteTwoAsync()).GetProperty("suggestedInstead").GetBoolean().Should().BeFalse("40% of it since the last review, at the threshold");
        var third = await DeleteTwoAsync();
        third.GetProperty("suggestedInstead").GetBoolean().Should().BeTrue();
        third.GetProperty("flagged")[0].GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Contain("CumulativeDeletion");
        _t.Collab.ProjectionOf(document).BlocksOf(section).Should().HaveCount(6);
    }

    [Fact]
    public async Task ApplyEdits_OutsideLiveSections_CountTowardTheDocumentsLedger_UntilAPersonReviews()
    {
        var lines = Enumerable.Range(0, 10).Select(i => $"Line {i} has six plain words here").ToList();
        var document = await _t.DocumentAsync(string.Join("\n", lines));

        async Task<JsonElement> DeleteTwoAsync()
        {
            var current = _t.Collab.ProjectionOf(document).Blocks.Where(b => b.SectionId is null);
            var result = await _t.CallAsync(_t.Member, "apply_edits", new
            {
                documentId = document,
                summary = "Trim",
                edits = current.Take(2).Select(b => new { op = "delete", block = b.Id, baseHash = b.Hash }).ToArray()
            });
            return result.Structured;
        }

        (await DeleteTwoAsync()).GetProperty("suggestedInstead").GetBoolean().Should().BeFalse("20% of the document");
        (await DeleteTwoAsync()).GetProperty("suggestedInstead").GetBoolean().Should().BeFalse("40% of it since the last review, at the threshold");
        _t.Live.DocumentLedgers.Ledgers[document].Should().Match<Arxtic.Domain.Pipeline.DocumentDeletionLedger>(l => l.BaselineWords == 70 && l.DeletedWords == 28);
        var third = await DeleteTwoAsync();
        third.GetProperty("suggestedInstead").GetBoolean().Should().BeTrue();
        third.GetProperty("flagged")[0].GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Contain("CumulativeDeletion");
        _t.Collab.ProjectionOf(document).Blocks.Should().HaveCount(6);

        // The agent rejecting what it was made to suggest isn't a review: the ledger stands.
        await _t.CallAsync(_t.Member, "reject_suggestion", new { suggestionId = third.GetProperty("suggestionId").GetGuid() });
        _t.Live.DocumentLedgers.Ledgers.Should().ContainKey(document);
        var fourth = await DeleteTwoAsync();
        fourth.GetProperty("suggestedInstead").GetBoolean().Should().BeTrue();

        // A person rejecting it in Arxtic is: the next direct change starts a new ledger from what the document shows.
        (await _t.Live.As(_t.Owner).PostAsync(_t.Live.Url($"suggestions/{fourth.GetProperty("suggestionId").GetGuid()}/reject"), null))
            .EnsureSuccessStatusCode();
        _t.Live.DocumentLedgers.Ledgers.Should().NotContainKey(document);
        (await DeleteTwoAsync()).GetProperty("suggestedInstead").GetBoolean().Should().BeFalse("a person reviewed the document");
        _t.Live.DocumentLedgers.Ledgers[document].Should().Match<Arxtic.Domain.Pipeline.DocumentDeletionLedger>(l => l.BaselineWords == 42 && l.DeletedWords == 14);
        _t.Live.Ledgers.Ledgers.Should().BeEmpty("no live section was involved");
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("unavailable")]
    public async Task CreateDocument_ReturnsItsIdWhenTheSuggestionFails(string failure)
    {
        if (failure == "conflict")
            _t.Collab.BeforePatch = id => _t.Collab.Edit(id, _t.Collab.BlockIds(id)[0], "Human edits");
        else
            _t.Collab.FailNext["GetProjection"] = new CollabUnavailableException("Answer lost");
        var result = await _t.CallAsync(_t.Member, "create_document",
            new { projectId = _t.Live.Roadmap.Id, title = "Plan", markdown = "First step" }, ToolScope.Read | ToolScope.Suggest);
        var document = result.Structured.GetProperty("documentId").GetGuid();
        result.Structured.GetProperty("partial").GetBoolean().Should().BeTrue();
        result.Structured.GetProperty("recovery").GetString().Should().Contain("propose_edits");
        _t.Collab.ProjectionOf(document).Blocks.Single().Markdown.Should().Be(failure == "conflict" ? "Human edits" : "");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateDocument_LiveTemplateRequiresApplyForEveryMcpCaller(bool isConnector)
    {
        var caller = _t.Caller(_t.Member, ToolScope.Read | ToolScope.Manage | ToolScope.Suggest) with { IsConnector = isConnector };
        var input = new
        {
            projectId = _t.Live.Roadmap.Id,
            title = "New research",
            templateKey = "research-digest",
            inputs = new { feed = new { config = new { feedUrl = "https://example.com/feed" } } }
        };

        await _t.RefusedAsync(caller, "create_document", input, ToolErrors.InsufficientScope);
        var result = await _t.CallAsync(caller with { Scopes = caller.Scopes | ToolScope.Apply }, "create_document", input);
        result.Structured.GetProperty("documentId").GetGuid().Should().NotBeEmpty();
    }

    [Fact]
    public async Task CreateDocument_WithSuggest_StartsEmptyWithTheContentAsASuggestion_AndWithApply_WritesIt()
    {
        var suggested = await _t.CallAsync(_t.Member, "create_document", new { projectId = _t.Live.Roadmap.Id, title = "Plan", markdown = "# Plan\nFirst step" },
            ToolScope.Read | ToolScope.Suggest);
        var document = suggested.Structured.GetProperty("documentId").GetGuid();
        var suggestion = _t.Live.Store.Suggestions.Single(s => s.Id == suggested.Structured.GetProperty("suggestionId").GetGuid());
        (suggestion.AuthorKind, suggestion.DocumentId, suggestion.IsPending).Should().Be((SuggestionAuthorKind.Agent, document, true));
        _t.Collab.ProjectionOf(document).Blocks.Should().ContainSingle().Which.Markdown.Should().BeEmpty();

        var applied = await _t.CallAsync(_t.Member, "create_document", new { projectId = _t.Live.Roadmap.Id, title = "Plan 2", markdown = "# Plan\nFirst step" },
            ToolScope.Read | ToolScope.Apply);
        applied.Structured.GetProperty("suggestionId").ValueKind.Should().Be(JsonValueKind.Null);
        _t.Collab.ProjectionOf(applied.Structured.GetProperty("documentId").GetGuid()).Blocks.Select(b => b.Markdown).Should().Equal("# Plan", "First step");

        await _t.RefusedAsync(_t.Member, "create_document", new { projectId = _t.Live.Roadmap.Id, title = "T", templateKey = "competitor-brief" },
            ToolErrors.InsufficientScope, ToolScope.Suggest);
        await _t.RefusedAsync(_t.Member, "create_document", new { projectId = _t.Live.Elsewhere.Id, title = "T" }, ToolErrors.NotFound);
        await _t.RefusedAsync(_t.Viewer, "create_document", new { projectId = _t.Live.Roadmap.Id, title = "T" }, ToolErrors.Forbidden);
        await _t.RefusedAsync(_t.Member, "create_document", new { projectId = _t.Live.Roadmap.Id, title = "T" }, ToolErrors.InsufficientScope,
            ToolScope.Read | ToolScope.Comment);
    }

    [Fact]
    public async Task AcceptAndRejectSuggestion_ResolveAnAgentsSuggestion()
    {
        var (document, section, blocks, _) = await DocumentWithSectionAsync();
        var proposed = await _t.CallAsync(_t.Member, "propose_edits", new
        {
            documentId = document,
            sectionId = section,
            summary = "Two changes",
            edits = new object[]
            {
                new { op = "replace", block = blocks[2], markdown = "Starter is $12 a month", baseHash = Hash("Starter is $12") },
                new { op = "replace", block = blocks[3], markdown = "Pro is $30 a month", baseHash = Hash("Pro is $30") }
            }
        });
        var id = proposed.Structured.GetProperty("suggestionId").GetGuid();

        await _t.RefusedAsync(_t.Viewer, "accept_suggestion", new { suggestionId = id }, ToolErrors.Forbidden);
        await _t.RefusedAsync(_t.Owner, "accept_suggestion", new { suggestionId = id }, ToolErrors.InsufficientScope, ToolScope.Read | ToolScope.Suggest);

        var rejected = await _t.CallAsync(_t.Owner, "reject_suggestion", new { suggestionId = id, blocks = new[] { blocks[3] } });
        rejected.Structured.GetProperty("status").GetString().Should().Be("Pending");
        var accepted = await _t.CallAsync(_t.Owner, "accept_suggestion", new { suggestionId = id });
        accepted.Structured.GetProperty("status").GetString().Should().Be("PartiallyAccepted");
        _t.Collab.MarkdownOf(document, section).Should().Be("Starter is $12 a month\nPro is $30");
        await _t.RefusedAsync(_t.Owner, "accept_suggestion", new { suggestionId = id }, ToolErrors.SuggestionResolved);
    }

    [Fact]
    public async Task AcceptSuggestion_RefusesWhatApplyEditsSuggestedInstead_APersonAcceptsItInTheApp()
    {
        var (document, section, blocks, _) = await DocumentWithSectionAsync();
        // An apply token's direct edit with an unsupported figure is suggested instead...
        var applied = await _t.CallAsync(_t.Member, "apply_edits", new
        {
            documentId = document,
            sectionId = section,
            summary = "Starter went up",
            edits = new[] { new { op = "replace", block = blocks[2], markdown = "Starter is $99", baseHash = Hash("Starter is $12") } }
        });
        applied.Structured.GetProperty("suggestedInstead").GetBoolean().Should().BeTrue();
        var id = applied.Structured.GetProperty("suggestionId").GetGuid();

        // ...and the same token (or any agent of the workspace) can't then accept it.
        var refused = await _t.RefusedAsync(_t.Member, "accept_suggestion", new { suggestionId = id }, ToolErrors.NeedsPerson);
        refused.Message.Should().Contain("UnsupportedNumber");
        await _t.RefusedAsync(_t.Owner, "accept_suggestion", new { suggestionId = id, blocks = new[] { blocks[2] } }, ToolErrors.NeedsPerson);
        _t.Live.Store.Suggestions.Single(s => s.Id == id).IsPending.Should().BeTrue();
        _t.Collab.MarkdownOf(document, section).Should().Contain("Starter is $12", "nothing went in");
        // The refusal comes after the usual checks.
        await _t.RefusedAsync(_t.Viewer, "accept_suggestion", new { suggestionId = id }, ToolErrors.Forbidden);
        await _t.RefusedAsync(_t.Caller(_t.Outsider, workspace: _t.Other), "accept_suggestion", new { suggestionId = id }, ToolErrors.NotFound);

        // A person accepts it through the API, as the app does.
        var accepted = await _t.Collaboration.As(_t.Owner).PostAsync(_t.Collaboration.Url($"suggestions/{id}/accept"), null);
        accepted.EnsureSuccessStatusCode();
        _t.Collab.MarkdownOf(document, section).Should().Contain("Starter is $99");
    }

    [Theory]
    [InlineData("apply_edits")]
    [InlineData("propose_edits")]
    public async Task AcceptSuggestion_RefusesALargeDeletion_ButRejectingItIsFine(string tool)
    {
        var document = await _t.DocumentAsync("# Notes\nOne two three four five six seven eight nine ten\nEleven twelve");
        var blocks = _t.Collab.BlockIds(document);
        var applied = await _t.CallAsync(_t.Member, tool, new
        {
            documentId = document,
            summary = "Remove the notes",
            edits = new[] { new { op = "delete", block = blocks[1], baseHash = Hash("One two three four five six seven eight nine ten") } }
        });
        var id = applied.Structured.GetProperty("suggestionId").GetGuid();

        (await _t.RefusedAsync(_t.Member, "accept_suggestion", new { suggestionId = id }, ToolErrors.NeedsPerson)).Message.Should().Contain("LargeDeletion");
        _t.Collab.ProjectionOf(document).Blocks.Should().HaveCount(3, "the deletion still waits for a person");

        var rejected = await _t.CallAsync(_t.Member, "reject_suggestion", new { suggestionId = id });
        rejected.Structured.GetProperty("status").GetString().Should().Be("Rejected");
        _t.Collab.ProjectionOf(document).Blocks.Should().HaveCount(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolAcceptance_CannotSplitDeletionsAcrossSmallProposals(bool inSection)
    {
        var lines = Enumerable.Range(0, 10).Select(i => $"Line {i} has six plain words here").ToList();
        var document = await _t.DocumentAsync(string.Join("\n", lines));
        Guid? section = inSection ? await _t.SectionAsync(document) : null;
        var blocks = _t.Collab.ProjectionOf(document).Blocks.Where(b => b.SectionId == section).ToList();

        // Propose everything before accepting anything. The budget must reflect earlier acceptances.
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var pair = blocks.Skip(i * 2).Take(2);
            var proposed = await _t.CallAsync(_t.Member, "propose_edits", new
            {
                documentId = document, sectionId = section, summary = "Trim",
                edits = pair.Select(b => new { op = "delete", block = b.Id, baseHash = b.Hash }).ToArray()
            });
            ids.Add(proposed.Structured.GetProperty("suggestionId").GetGuid());
        }
        foreach (var id in ids.Take(2))
            await _t.CallAsync(_t.Member, "accept_suggestion", new { suggestionId = id });
        if (inSection)
            await _t.CallAsync(_t.Member, "update_live_section", new { sectionId = section, title = "Renamed by agent" });
        var refused = await _t.RefusedAsync(_t.Member, "accept_suggestion", new { suggestionId = ids[2] }, ToolErrors.NeedsPerson);
        refused.Message.Should().Contain("CumulativeDeletion");
        _t.Collab.ProjectionOf(document).Blocks.Where(b => b.SectionId == section).Should().HaveCount(6);
    }

    [Fact]
    public async Task EditTools_AreRefused_WithoutTheScope_ForViewers_Guests_AndOtherWorkspaces()
    {
        var (document, section, blocks, _) = await DocumentWithSectionAsync();
        var edit = new { documentId = document, summary = "x", edits = new[] { new { op = "insert_after", block = blocks[1], markdown = "New" } } };

        await _t.RefusedAsync(_t.Member, "propose_edits", edit, ToolErrors.InsufficientScope, ToolScope.Read | ToolScope.Apply);
        await _t.RefusedAsync(_t.Member, "apply_edits", edit, ToolErrors.InsufficientScope, ToolScope.Read | ToolScope.Suggest);
        foreach (var tool in new[] { "propose_edits", "apply_edits" })
        {
            await _t.RefusedAsync(_t.Viewer, tool, edit, ToolErrors.Forbidden);
            await _t.RefusedAsync(_t.GuestCommenter, tool, edit, ToolErrors.NotFound);
            await _t.RefusedAsync(_t.Outsider, tool, edit, ToolErrors.NotFound);
            await _t.RefusedAsync(_t.Caller(_t.Outsider, workspace: _t.Other), tool, edit, ToolErrors.NotFound);
        }
        _t.Collab.Patches.Should().BeEmpty();
        await _t.RefusedAsync(_t.Member, "propose_edits", new { documentId = document, summary = "x", edits = new[] { new { op = "replace", block = blocks[1], markdown = "New" } } },
            ToolErrors.InvalidInput);
        await _t.RefusedAsync(_t.Member, "propose_edits", new { documentId = document, sectionId = Guid.NewGuid(), summary = "x", edit.edits }, ToolErrors.NotFound);
        await _t.RefusedAsync(_t.Member, "propose_edits", new { documentId = Guid.NewGuid(), sectionId = section, summary = "x", edit.edits }, ToolErrors.NotFound);
    }

    [Fact]
    public async Task TheAssistantsEdits_AreAlwaysSuggestions_AttributedToIt()
    {
        var (document, section, blocks, _) = await DocumentWithSectionAsync();
        await using var scope = _t.Live.Factory.Services.CreateAsyncScope();
        var proposer = scope.ServiceProvider.GetRequiredService<EditProposer>();
        var caller = _t.Caller(_t.Member, ToolScope.Read, client: ToolClient.Assistant);

        var result = await proposer.ProposeAsync(caller, PatchAuthor.Assistant, new EditProposal(document, null, "Shorter",
            [new ProposedEdit(PatchOp.Replace, blocks[1], "Intro", Hash("Intro words here"), [])], Blocks: [blocks[1]]), direct: false, default);

        var stored = _t.Live.Store.Suggestions.Single(s => s.Id == result.SuggestionId);
        (stored.AuthorKind, stored.AuthorName).Should().Be((SuggestionAuthorKind.Assistant, "Arxtic for Max"));
        var outside = await proposer.ProposeAsync(caller, PatchAuthor.Assistant, new EditProposal(document, null, "Out of the selection",
            [new ProposedEdit(PatchOp.Replace, blocks[4], "Outro", Hash("Outro words here"), [])], Blocks: [blocks[1]]), direct: false, default);
        outside.Dropped.Should().ContainSingle().Which.Reason.Should().Be("OutsideScope");
        var direct = () => proposer.ProposeAsync(caller, PatchAuthor.Assistant, new EditProposal(document, null, "x",
            [new ProposedEdit(PatchOp.InsertAfter, blocks[1], "y", null, [])]), direct: true, default);
        await direct.Should().ThrowAsync<RuleException>();

        // The assistant answers the person's own request in the editor: its suggestions, in a section or outside, notify
        // nobody, the document's creator included.
        var inSection = await proposer.ProposeAsync(caller, PatchAuthor.Assistant, new EditProposal(document, section, "Cheaper",
            [new ProposedEdit(PatchOp.Replace, blocks[2], "Starter is $10", Hash("Starter is $12"), [])]), direct: false, default);
        inSection.SuggestionId.Should().NotBeNull();
        _t.Live.Notifications.Notifications.Should().BeEmpty();
    }
}
