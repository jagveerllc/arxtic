using System.Text.Json;
using Arxtic.Application.Documents.Search;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Pipeline.Runs;
using Arxtic.Application.Tools;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Collaboration;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.LiveSections;
using FluentAssertions;
using Jagveer.Platform.Runtime.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Tools;

/// <summary>
/// The tools over the API in memory (<see cref="CollaborationApiHarness"/>: Owner, Admin, Member and Viewer of Acme, Otto
/// owning Other, and two guests with View and Comment shares). Each call resolves the registry in a new scope, as MCP
/// and the assistant do per request, and acts for one person in Acme (or <c>workspace</c>) with some scopes.
/// </summary>
public sealed class ToolsHarness : IAsyncDisposable
{
    public const ToolScope All = ToolScope.Read | ToolScope.Comment | ToolScope.Suggest | ToolScope.Apply | ToolScope.Manage;

    public CollaborationApiHarness Collaboration { get; }

    /// <summary>Search results the test sets (the real search is PostgreSQL's).</summary>
    public FakeDocumentSearch Search { get; } = new();

    public ToolsHarness(Dictionary<string, string?>? settings = null, Action<IServiceCollection>? more = null)
    {
        Collaboration = new CollaborationApiHarness(settings, services =>
        {
            services.AddSingleton<IDocumentSearch>(Search);
            more?.Invoke(services);
        });
    }

    public LiveSectionsApiHarness Live => Collaboration.Live;
    public LiveCollabClient Collab => Collaboration.Collab;
    public User Owner => Collaboration.Owner;
    public User Admin => Collaboration.Admin;
    public User Member => Collaboration.Member;
    public User Viewer => Collaboration.Viewer;
    public User Outsider => Collaboration.Outsider;
    public User GuestViewer => Collaboration.GuestViewer;
    public User GuestCommenter => Collaboration.GuestCommenter;
    public Workspace Acme => Collaboration.Acme;
    public Workspace Other => Collaboration.Other;

    /// <summary>A caller for <paramref name="user"/> in <paramref name="workspace"/> (Acme), as an agent token would make it.</summary>
    public ToolCaller Caller(User user, ToolScope scopes = All, Workspace? workspace = null, ToolClient client = ToolClient.Mcp)
    {
        var ws = workspace ?? Acme;
        var name = user.DisplayName;
        return new ToolCaller(user.Sub, user.Id, name, ws.Id, ws.Slug, scopes, client,
            client == ToolClient.Mcp ? $"Claude ({name}'s agent)" : $"Arxtic for {name}", client == ToolClient.Mcp ? Guid.NewGuid() : null,
            client == ToolClient.Mcp ? "Claude" : null);
    }

    public async Task<ToolResult> CallAsync(ToolCaller caller, string tool, object? input = null, CancellationToken cancellationToken = default)
    {
        await using var scope = Live.Factory.Services.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<IToolRegistry>();
        var found = registry.Find(tool) ?? throw new InvalidOperationException($"No tool {tool}.");
        var result = await found.InvokeAsync(caller, JsonSerializer.SerializeToElement(input ?? new { }), cancellationToken);
        // Every answer fits its output schema and the bound.
        ToolSchema.FindError(result.Structured, found.OutputSchema).Should().BeNull($"{tool}'s answer fits its output schema");
        ArxticTool<object>.SizeOf(result.Structured, result.Text).Should().BeLessThanOrEqualTo(new ToolsOptions().MaxResultBytes);
        return result;
    }

    public Task<ToolResult> CallAsync(User user, string tool, object? input = null, ToolScope scopes = All) =>
        CallAsync(Caller(user, scopes), tool, input);

    /// <summary>Calls the tool and expects a refusal with <paramref name="code"/>.</summary>
    public async Task<ToolException> RefusedAsync(ToolCaller caller, string tool, object? input, string code)
    {
        var act = () => CallAsync(caller, tool, input);
        var refusal = (await act.Should().ThrowAsync<ToolException>()).Which;
        refusal.Code.Should().Be(code, $"{tool}: {refusal.Message}");
        return refusal;
    }

    public Task<ToolException> RefusedAsync(User user, string tool, object? input, string code, ToolScope scopes = All) =>
        RefusedAsync(Caller(user, scopes), tool, input, code);

    /// <summary>A document in Acme (one block per line), made by the Owner and shared with the two guests.</summary>
    public Task<Guid> DocumentAsync(string markdown = "# Pricing\nStarter is $12\nPro is $30") =>
        Collaboration.DocumentAsync(Owner, markdown);

    /// <summary>A live section wrapping the given top-level blocks (all of them by default), made by the Member.</summary>
    public async Task<Guid> SectionAsync(Guid documentId, IReadOnlyList<string>? wrap = null, string title = "Pricing") =>
        (await Live.CreateSectionAsync(documentId, new { title, placement = new { wrapBlocks = wrap ?? Collab.BlockIds(documentId) } }))
        .GetProperty("id").GetGuid();

    /// <summary>A section run's pending suggestion in <paramref name="sectionId"/> (each edit: op, block, Markdown).</summary>
    public async Task<Guid> SectionSuggestionAsync(Guid documentId, Guid sectionId, params (string Op, string Block, string Markdown)[] edits)
    {
        await using var scope = Live.Factory.Services.CreateAsyncScope();
        var applier = scope.ServiceProvider.GetRequiredService<SectionPatchApplier>();
        var section = Live.Store.Sections.Single(s => s.Id == sectionId);
        var document = Live.Documents.Documents.Single(d => d.Id == documentId);
        var projection = await Collab.GetProjectionAsync(documentId);
        var hashes = projection.Blocks.ToDictionary(b => b.Id, b => b.Hash, StringComparer.Ordinal);
        var planned = edits.Select(e => new PlannedEdit(
            new CollabPatchEdit(e.Op, e.Block, e.Markdown, e.Op is "replace" or "delete" ? hashes[e.Block] : null),
            new SuggestionEditDraft(e.Block, e.Op, e.Markdown, SuggestionEditVerdict.Ok, [], []),
            Direct: false)).ToList();
        var applied = await applier.ApplyAsync(section, document, Guid.NewGuid(), "Prices rose.", projection, planned, default);
        section.SetPendingSuggestions(Live.Store.Suggestions.Count(s => s.SectionId == sectionId && s.IsPending));
        return applied.Pending!.Id;
    }

    public IReadOnlyList<IArxticTool> Tools(ToolClient client)
    {
        using var scope = Live.Factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IToolRegistry>().For(client);
    }

    public ValueTask DisposeAsync() => Collaboration.DisposeAsync();
}
