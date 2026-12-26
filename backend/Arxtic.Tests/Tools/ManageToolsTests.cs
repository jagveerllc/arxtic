using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Tools;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.LiveSections;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Tools;

/// <summary>
/// The comment, source and live section tools (CONTRACTS C26.2): what they do, and that each is refused without its
/// scope, for a role that doesn't allow it, for guests and in another workspace.
/// </summary>
public sealed class ManageToolsTests : IAsyncLifetime
{
    private ToolsHarness _t = null!;

    public Task InitializeAsync()
    {
        _t = new ToolsHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _t.DisposeAsync();

    [Fact]
    public async Task Comment_AnchorsOnTheFirstOccurrenceOfTheQuote_AndReplyAddsToTheThread()
    {
        var document = await _t.DocumentAsync("# Pricing\nStarter is $12 and Starter is popular\nPro is $30");
        var block = _t.Collab.BlockIds(document)[1];

        var thread = await _t.CallAsync(_t.Member, "comment", new
        {
            documentId = document,
            anchor = new { block, quote = "Starter  is" },
            body = "Is this current?"
        });

        var json = thread.Structured;
        json.GetProperty("anchor").GetProperty("quote").GetString().Should().Be("Starter is");
        json.GetProperty("comments")[0].GetProperty("body").GetString().Should().Be("Is this current?");
        var stored = _t.Collaboration.Comments.Threads.Single();
        stored.CreatedByUserId.Should().Be(_t.Member.Id, "an agent comments as its person");
        _t.Collab.Calls.Should().Contain(c => c.Contains("comment", StringComparison.OrdinalIgnoreCase));

        var reply = await _t.CallAsync(_t.Owner, "reply", new { threadId = stored.Id, body = "Yes" });
        reply.Structured.GetProperty("body").GetString().Should().Be("Yes");
        stored.Comments.Should().HaveCount(2);

        // Each comment is its person's, shown "via" the agent that wrote it; one written in Arxtic names no agent.
        json.GetProperty("comments")[0].GetProperty("viaAgent").GetString().Should().Be("Claude");
        reply.Structured.GetProperty("viaAgent").GetString().Should().Be("Claude");
        stored.Comments.Select(c => (c.AuthorUserId, c.ViaAgent)).Should().Equal((_t.Member.Id, "Claude"), (_t.Owner.Id, "Claude"));
        await _t.Collaboration.ReplyAsync(_t.Admin, stored.Id, "In the app");
        var listed = await _t.Collaboration.As(_t.Owner).GetFromJsonAsync<JsonElement>(_t.Collaboration.Url($"documents/{document}/comments"));
        listed.GetProperty("items")[0].GetProperty("comments").EnumerateArray()
            .Select(c => (c.GetProperty("author").GetProperty("name").GetString(), c.GetProperty("viaAgent").GetString()))
            .Should().Equal(("Max", "Claude"), (_t.Owner.Name, "Claude"), (_t.Admin.Name, null));

        // Its person editing it in the app wrote the new text: it no longer names the agent.
        var first = stored.Comments[0].Id;
        (await _t.Collaboration.As(_t.Member).PutAsJsonAsync(_t.Collaboration.Url($"comments/{first}"), new { body = "Is this still current?" }))
            .EnsureSuccessStatusCode();
        var edited = await _t.Collaboration.As(_t.Owner).GetFromJsonAsync<JsonElement>(_t.Collaboration.Url($"documents/{document}/comments"));
        edited.GetProperty("items")[0].GetProperty("comments")[0].GetProperty("viaAgent").ValueKind.Should().Be(JsonValueKind.Null);
        edited.GetProperty("items")[0].GetProperty("comments")[1].GetProperty("viaAgent").GetString().Should().Be("Claude");

        var whole = await _t.CallAsync(_t.Member, "comment", new { documentId = document, body = "General note" });
        whole.Structured.GetProperty("anchor").ValueKind.Should().Be(JsonValueKind.Null);
        await _t.RefusedAsync(_t.Member, "comment", new { documentId = document, anchor = new { block, quote = "Enterprise" }, body = "x" }, ToolErrors.InvalidInput);
        await _t.RefusedAsync(_t.Member, "comment", new { documentId = document, anchor = new { block = "nope", quote = "Starter" }, body = "x" }, ToolErrors.InvalidInput);
    }

    [Fact]
    public async Task Comment_FollowsTheDocumentsLevels()
    {
        var document = await _t.DocumentAsync();
        await _t.RefusedAsync(_t.Viewer, "comment", new { documentId = document, body = "x" }, ToolErrors.Forbidden);
        _t.Collaboration.Grants.Grant(_t.Viewer, document, Application.Documents.DocumentAccessLevel.Comment);
        await _t.CallAsync(_t.Viewer, "comment", new { documentId = document, body = "A Viewer raised to Comment by a share comments" });

        await _t.RefusedAsync(_t.GuestCommenter, "comment", new { documentId = document, body = "x" }, ToolErrors.NotFound);
        await _t.RefusedAsync(_t.Caller(_t.Outsider, workspace: _t.Other), "comment", new { documentId = document, body = "x" }, ToolErrors.NotFound);
        await _t.RefusedAsync(_t.Member, "comment", new { documentId = document, body = "x" }, ToolErrors.InsufficientScope, ToolScope.Read | ToolScope.Suggest);
        await _t.RefusedAsync(_t.Member, "reply", new { threadId = Guid.NewGuid(), body = "x" }, ToolErrors.NotFound);
    }

    [Fact]
    public async Task AddSource_AddsAWebPageOrFeed_AndNothingThatHoldsSecrets()
    {
        var result = await _t.CallAsync(_t.Member, "add_source", new
        {
            projectId = _t.Live.Roadmap.Id,
            name = "Competitor pricing",
            connector = "WebPage",
            config = new { url = "https://example.com/pricing" },
            checkInterval = "Daily"
        });

        result.Structured.GetProperty("connector").GetString().Should().Be("WebPage");
        result.Structured.GetProperty("url").GetString().Should().Be("https://example.com/pricing");
        var source = _t.Live.Sources.Sources.Single(s => s.Id == result.Structured.GetProperty("id").GetGuid());
        (source.ProjectId, source.ConnectorType).Should().Be((_t.Live.Roadmap.Id, ConnectorType.WebPage));

        var refused = new { projectId = _t.Live.Roadmap.Id, name = "Repo", connector = "GitHub", config = new { url = "https://github.com/a/b" } };
        await _t.RefusedAsync(_t.Member, "add_source", refused, ToolErrors.InvalidInput);
        var feed = new { projectId = _t.Live.Roadmap.Id, name = "Feed", connector = "Rss", config = new { feedUrl = "https://example.com/feed.xml" } };
        await _t.RefusedAsync(_t.Member, "add_source", feed, ToolErrors.InsufficientScope, ToolScope.Read | ToolScope.Suggest | ToolScope.Apply);
        await _t.RefusedAsync(_t.Viewer, "add_source", feed, ToolErrors.Forbidden);
        await _t.RefusedAsync(_t.Member, "add_source", feed with { projectId = _t.Live.Elsewhere.Id }, ToolErrors.NotFound);
        await _t.RefusedAsync(_t.GuestViewer, "add_source", feed, ToolErrors.NotFound);
    }

    [Fact]
    public async Task CreateAndUpdateLiveSection_FollowTheApi_AndApplyAutomaticallyNeedsApply()
    {
        var document = await _t.DocumentAsync();
        var blocks = _t.Collab.BlockIds(document);
        var source = _t.Live.AddSource();

        var created = await _t.CallAsync(_t.Member, "create_live_section", new
        {
            documentId = document,
            title = "Pricing",
            instruction = "Keep the prices current",
            inputs = new[] { new { kind = "Source", sourceId = source.Id } },
            placement = new { wrapBlocks = new[] { blocks[1], blocks[2] } }
        }, ToolScope.Read | ToolScope.Manage);

        var id = created.Structured.GetProperty("id").GetGuid();
        created.Structured.GetProperty("changes").GetString().Should().Be("AskFirst");
        _t.Collab.ProjectionOf(document).Section(id)!.Blocks.Should().Equal(blocks[1], blocks[2]);

        await _t.RefusedAsync(_t.Member, "update_live_section", new { sectionId = id, changes = "ApplyAutomatically" },
            ToolErrors.InsufficientScope, ToolScope.Read | ToolScope.Manage);
        var updated = await _t.CallAsync(_t.Member, "update_live_section", new { sectionId = id, changes = "ApplyAutomatically", status = "Paused" });
        (updated.Structured.GetProperty("changes").GetString(), updated.Structured.GetProperty("status").GetString())
            .Should().Be(("ApplyAutomatically", "Paused"));

        // Self-hosted OAuth callers have no connector flag. Both paths need Apply for an existing automatic section.
        foreach (var isConnector in new[] { false, true })
        {
            var manageOnly = _t.Caller(_t.Member, ToolScope.Read | ToolScope.Manage) with { IsConnector = isConnector };
            await _t.RefusedAsync(manageOnly, "update_live_section", new { sectionId = id, instruction = "Rewrite everything" }, ToolErrors.Forbidden);
            await _t.RefusedAsync(manageOnly, "run_section", new { sectionId = id }, ToolErrors.Forbidden);
        }
        await _t.RefusedAsync(_t.Member, "create_live_section", new { documentId = document, changes = "ApplyAutomatically" },
            ToolErrors.InsufficientScope, ToolScope.Read | ToolScope.Manage);
        await _t.RefusedAsync(_t.Member, "create_live_section", new { documentId = document }, ToolErrors.InsufficientScope, ToolScope.Read | ToolScope.Apply);
        await _t.RefusedAsync(_t.Viewer, "create_live_section", new { documentId = document }, ToolErrors.Forbidden);
        await _t.RefusedAsync(_t.Viewer, "update_live_section", new { sectionId = id, title = "Mine" }, ToolErrors.Forbidden);
        await _t.RefusedAsync(_t.Caller(_t.Outsider, workspace: _t.Other), "update_live_section", new { sectionId = id, title = "Mine" }, ToolErrors.NotFound);
        await _t.RefusedAsync(_t.Member, "create_live_section", new { documentId = document, placement = new { wrapBlocks = new[] { blocks[0] }, afterBlock = blocks[0] } },
            ToolErrors.InvalidInput);
    }

    [Fact]
    public async Task RunSection_IsUpdateNow_GatedAndMeteredForThePerson()
    {
        await using var ai = new ToolsHarness(LiveSectionsApiHarness.WithAi());
        var document = await ai.DocumentAsync();
        var section = await ai.SectionAsync(document);

        var result = await ai.CallAsync(ai.Member, "run_section", new { sectionId = section });

        var job = ai.Live.Jobs.Jobs.Single(j => j.Id == result.Structured.GetProperty("jobId").GetGuid());
        (job.Kind, job.Trigger, job.RequestedByUserId).Should().Be((JobKind.RunSection, TriggerType.Manual, ai.Member.Id));
        ai.Live.Factory.Usage.Reserved.Should().ContainSingle().Which.AccountSub.Should().Be(ai.Member.Sub);
        result.Structured.GetProperty("followUp").GetBoolean().Should().BeFalse();

        await ai.RefusedAsync(ai.Viewer, "run_section", new { sectionId = section }, ToolErrors.Forbidden);
        await ai.RefusedAsync(ai.Member, "run_section", new { sectionId = section }, ToolErrors.InsufficientScope, ToolScope.Read | ToolScope.Apply);

        // Without AI on the server, a run that needs the model is refused as the API refuses it.
        var noAi = await _t.SectionAsync(await _t.DocumentAsync());
        await _t.RefusedAsync(_t.Member, "run_section", new { sectionId = noAi }, ToolErrors.AiUnavailable);
    }
}
