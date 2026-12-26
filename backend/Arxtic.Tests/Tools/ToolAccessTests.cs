using Arxtic.Application.Tools;
using Arxtic.Domain.Users;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Tools;

/// <summary>
/// The access matrix for tools (CONTRACTS C26.1): the scope first, then the caller's membership and role today, as the
/// API checks them. Guests have no tools, another workspace's IDs are not found, and a token without the tool's scope
/// is refused whatever the role.
/// </summary>
public sealed class ToolAccessTests : IAsyncLifetime
{
    private ToolsHarness _t = null!;
    private Guid _document;
    private Guid _section;

    public async Task InitializeAsync()
    {
        _t = new ToolsHarness();
        _document = await _t.DocumentAsync();
        _section = await _t.SectionAsync(_document);
    }

    public async Task DisposeAsync() => await _t.DisposeAsync();

    /// <summary>Each Read tool with an input that names Acme's document, section or project.</summary>
    private IEnumerable<(string Tool, object Input)> ReadCalls() =>
    [
        ("list_projects", new { }),
        ("search", new { query = "pricing" }),
        ("list_documents", new { projectId = _t.Live.Roadmap.Id }),
        ("read_document", new { documentId = _document }),
        ("list_suggestions", new { documentId = _document }),
        ("list_comments", new { documentId = _document }),
        ("section_status", new { sectionId = _section }),
        ("list_sources", new { documentId = _document })
    ];

    [Fact]
    public async Task Members_ReadEverything_AndViewers_AllButComments()
    {
        foreach (var user in new[] { _t.Owner, _t.Admin, _t.Member })
        foreach (var (tool, input) in ReadCalls())
            await _t.CallAsync(user, tool, input);

        foreach (var (tool, input) in ReadCalls())
        {
            if (tool == "list_comments")
                await _t.RefusedAsync(_t.Viewer, tool, input, ToolErrors.Forbidden);
            else
                await _t.CallAsync(_t.Viewer, tool, input);
        }
    }

    [Fact]
    public async Task ATokenWithoutTheScope_IsRefused_WhateverTheRole()
    {
        foreach (var (tool, input) in ReadCalls())
            await _t.RefusedAsync(_t.Owner, tool, input, ToolErrors.InsufficientScope, ToolScope.Comment | ToolScope.Suggest | ToolScope.Apply | ToolScope.Manage);
        await _t.RefusedAsync(_t.Owner, "read_document", new { documentId = Guid.NewGuid() }, ToolErrors.InsufficientScope, ToolScope.None);
    }

    [Fact]
    public async Task Guests_HaveNoTools_EvenOnADocumentSharedWithThem()
    {
        foreach (var guest in new[] { _t.GuestViewer, _t.GuestCommenter })
        foreach (var (tool, input) in ReadCalls())
            await _t.RefusedAsync(guest, tool, input, ToolErrors.NotFound);
    }

    [Fact]
    public async Task AnotherWorkspace_IsNotFound()
    {
        // Otto isn't a member of Acme: a caller for Acme is refused before anything is read.
        foreach (var (tool, input) in ReadCalls())
            await _t.RefusedAsync(_t.Outsider, tool, input, ToolErrors.NotFound);

        // In his own workspace, Acme's IDs are not found.
        var other = _t.Caller(_t.Outsider, workspace: _t.Other);
        foreach (var (tool, input) in ReadCalls().Where(c => c.Tool is not ("list_projects" or "search" or "list_documents")))
            await _t.RefusedAsync(other, tool, input, ToolErrors.NotFound);
        (await _t.CallAsync(other, "list_documents", new { projectId = _t.Live.Roadmap.Id }))
            .Structured.GetProperty("documents").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task ACallerMadeForAnotherWorkspaceOrPerson_IsNotFound()
    {
        // A caller whose workspace ID doesn't match its slug (a token bound to another workspace) reaches nothing.
        var mismatched = _t.Caller(_t.Member) with { WorkspaceId = _t.Other.Id };
        await _t.RefusedAsync(mismatched, "list_projects", new { }, ToolErrors.NotFound);
        var impostor = _t.Caller(_t.Member) with { UserId = _t.Owner.Id };
        await _t.RefusedAsync(impostor, "list_projects", new { }, ToolErrors.NotFound);
    }

    [Fact]
    public async Task ARemovedMember_IsRefusedOnTheNextCall()
    {
        var caller = _t.Caller(_t.Member);
        await _t.CallAsync(caller, "read_document", new { documentId = _document });

        _t.Live.Factory.Workspaces.Members.RemoveAll(m => m.WorkspaceId == _t.Acme.Id && m.UserId == _t.Member.Id);

        await _t.RefusedAsync(caller, "read_document", new { documentId = _document }, ToolErrors.NotFound);
    }

    [Fact]
    public async Task InputThatDoesntFitTheSchema_IsInvalidInput()
    {
        await _t.RefusedAsync(_t.Member, "read_document", new { documentId = "not-a-uuid" }, ToolErrors.InvalidInput);
        await _t.RefusedAsync(_t.Member, "read_document", new { documentId = _document, extra = 1 }, ToolErrors.InvalidInput);
        await _t.RefusedAsync(_t.Member, "read_document", new { }, ToolErrors.InvalidInput);
        await _t.RefusedAsync(_t.Member, "read_document", new { documentId = _document, maxBlocks = 501 }, ToolErrors.InvalidInput);
        await _t.RefusedAsync(_t.Member, "search", new { query = "" }, ToolErrors.InvalidInput);
        await _t.RefusedAsync(_t.Member, "search", new { query = "x", limit = 21 }, ToolErrors.InvalidInput);
        var refusal = await _t.RefusedAsync(_t.Member, "list_suggestions", new { documentId = _document, status = "Nope" }, ToolErrors.InvalidInput);
        refusal.Message.Should().Contain("status");
    }

    /// <summary>Each tool that changes something, with an input that names Acme's objects (made in <see cref="WriteCallsAsync"/>).</summary>
    private async Task<IReadOnlyList<(string Tool, ToolScope Scope, object Input)>> WriteCallsAsync()
    {
        var blocks = _t.Collab.BlockIds(_document, _section);
        var proposed = await _t.CallAsync(_t.Member, "propose_edits", new
        {
            documentId = _document, sectionId = _section, summary = "x",
            edits = new[] { new { op = "insert_after", block = blocks[0], markdown = "Added" } }
        });
        var suggestion = proposed.Structured.GetProperty("suggestionId").GetGuid();
        var thread = (await _t.CallAsync(_t.Member, "comment", new { documentId = _document, body = "A thread" })).Structured.GetProperty("id").GetGuid();
        var edits = new[] { new { op = "insert_after", block = blocks[0], markdown = "More" } };
        return
        [
            ("propose_edits", ToolScope.Suggest, new { documentId = _document, sectionId = _section, summary = "x", edits }),
            ("apply_edits", ToolScope.Apply, new { documentId = _document, sectionId = _section, summary = "x", edits }),
            ("create_project", ToolScope.Apply, new { name = "New project" }),
            ("create_document", ToolScope.Suggest, new { projectId = _t.Live.Roadmap.Id, title = "New" }),
            ("accept_suggestion", ToolScope.Apply, new { suggestionId = suggestion }),
            ("reject_suggestion", ToolScope.Apply, new { suggestionId = suggestion }),
            ("comment", ToolScope.Comment, new { documentId = _document, body = "x" }),
            ("reply", ToolScope.Comment, new { threadId = thread, body = "x" }),
            ("add_source", ToolScope.Manage, new { projectId = _t.Live.Roadmap.Id, name = "Page", connector = "WebPage", config = new { url = "https://example.com/" } }),
            ("create_live_section", ToolScope.Manage, new { documentId = _document }),
            ("update_live_section", ToolScope.Manage, new { sectionId = _section, title = "Renamed" }),
            ("run_section", ToolScope.Manage, new { sectionId = _section })
        ];
    }

    [Fact]
    public async Task EveryWriteTool_IsRefused_WithoutItsScope_ForViewers_Guests_AndOtherWorkspaces()
    {
        var calls = await WriteCallsAsync();
        calls.Select(c => c.Tool).Should().BeEquivalentTo(
            _t.Tools(ToolClient.Mcp).Where(t => t.Scope != ToolScope.Read).Select(t => t.Name), "every write tool is in the matrix");
        foreach (var (tool, scope, input) in calls)
        {
            await _t.RefusedAsync(_t.Owner, tool, input, ToolErrors.InsufficientScope, ToolScope.Read);
            await _t.RefusedAsync(_t.Owner, tool, input, ToolErrors.InsufficientScope, ToolsHarness.All & ~scope & ~(tool == "create_document" ? ToolScope.Apply : 0));
            await _t.RefusedAsync(_t.Viewer, tool, input, ToolErrors.Forbidden);
            await _t.RefusedAsync(_t.GuestCommenter, tool, input, ToolErrors.NotFound);
            await _t.RefusedAsync(_t.Outsider, tool, input, ToolErrors.NotFound);
            var elsewhere = _t.Caller(_t.Outsider, workspace: _t.Other);
            if (tool == "create_project")
            {
                // This tool has no target object. It can only create in the caller's own workspace.
                await _t.RefusedAsync(elsewhere with { WorkspaceId = _t.Acme.Id }, tool, input, ToolErrors.NotFound);
                var created = await _t.CallAsync(elsewhere, tool, input);
                var id = created.Structured.GetProperty("projectId").GetGuid();
                _t.Live.Projects.Projects.Single(p => p.Id == id).WorkspaceId.Should().Be(_t.Other.Id);
            }
            else
                await _t.RefusedAsync(elsewhere, tool, input, ToolErrors.NotFound);
        }
    }

    [Fact]
    public async Task AnUnknownDocument_IsNotFound()
    {
        await _t.RefusedAsync(_t.Member, "read_document", new { documentId = Guid.NewGuid() }, ToolErrors.NotFound);
        await _t.RefusedAsync(_t.Member, "section_status", new { sectionId = Guid.NewGuid() }, ToolErrors.NotFound);
    }

}
