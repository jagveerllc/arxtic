using Jagveer.Platform.Contracts;
using Jagveer.Platform.Contracts.Problems;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Application.Collaboration.Comments;
using Arxtic.Application.Documents.Queries;
using Arxtic.Application.Documents.Reviews;
using Arxtic.Application.Documents.Search;
using Arxtic.Application.LiveSections.Queries;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.Projects.Queries;
using Arxtic.Application.Sources.Queries;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Workspaces;
using static Jagveer.Platform.Runtime.Tools.ToolSchema;

namespace Arxtic.Application.Tools;

/// <summary>Checks the tools share.</summary>
public static class ToolAccess
{
    /// <summary>
    /// A project of the caller's workspace, with their role allowing <paramref name="permission"/>; one of another
    /// workspace is not found, as on the API's workspace routes.
    /// </summary>
    public static async Task<ProjectMembership> RequireProjectAsync(
        ToolServices services, ToolCaller caller, Guid projectId, WorkspacePermission permission, CancellationToken cancellationToken)
    {
        var (_, membership) = await ProjectAccess.RequireMembershipAsync(
            services.Users, services.Access, caller.Sub, projectId, permission, cancellationToken);
        if (membership.Workspace.Id != caller.WorkspaceId)
            throw new RuleException(404, "Project not found.");
        return membership;
    }
}

/// <summary><c>list_projects</c>: the workspace's projects (C26.2).</summary>
public sealed class ListProjectsTool(ToolServices services) : ArxticTool<ListProjectsTool.Input>(services)
{
    public sealed record Input;

    public sealed record Project(Guid Id, string Name, bool Archived);

    public const int MaxProjects = 100;

    private static readonly JsonElement InputJson = Root(Obj());

    private static readonly JsonElement OutputJson = Root(Obj(
        Req("projects", List(Obj(Req("id", Id()), Req("name", Str()), Req("archived", Bool())), maxItems: MaxProjects)),
        Req("truncated", Bool())));

    public override string Name => "list_projects";
    public override string Description => "Lists the workspace's projects (at most 100), newest first. Documents and sources belong to a project.";
    public override ToolScope Scope => ToolScope.Read;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        var projects = await Services.Mediator.Send(new ListWorkspaceProjectsQuery(caller.Sub, caller.WorkspaceSlug), cancellationToken);
        var list = projects.Select(p => new Project(p.Id, p.Name, p.ArchivedAt is not null)).ToList();
        return FitList(list, MaxProjects, (items, cut) => new { projects = items, truncated = cut });
    }
}

/// <summary><c>search</c>: the workspace's documents by their words, then by what they mean (C26.2), snippets as plain text.</summary>
public sealed class SearchTool(ToolServices services) : ArxticTool<SearchTool.Input>(services)
{
    public sealed record Input(string Query, Guid? ProjectId, int? Limit);

    public sealed record Hit(Guid DocumentId, Guid ProjectId, string Title, string Snippet, DateTime UpdatedAt);

    public const int MaxLimit = 20;
    public const int DefaultLimit = 10;
    public const int MaxSnippetLength = 300;

    private static readonly JsonElement InputJson = Root(Obj(
        Req("query", Str("Words to find; the last one also matches as a prefix", maxLength: SearchDocumentsQueryValidator.MaxQueryLength, minLength: 1)),
        Opt("projectId", Id("Only this project's documents")),
        Opt("limit", Int(1, MaxLimit, $"At most this many hits (default {DefaultLimit})"))));

    private static readonly JsonElement OutputJson = Root(Obj(
        Req("hits", List(Obj(
            Req("documentId", Id()),
            Req("projectId", Id()),
            Req("title", Str()),
            Req("snippet", Str("Plain text around the match", maxLength: MaxSnippetLength)),
            Req("updatedAt", Timestamp())), maxItems: MaxLimit)),
        Req("truncated", Bool())));

    public override string Name => "search";
    public override string Description =>
        "Searches the workspace's documents (not those in the trash) by their words. Title matches rank first, and documents that say something related in other words come last. Returns at most 20 hits with a short plain-text snippet.";
    public override ToolScope Scope => ToolScope.Read;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        var query = new SearchDocumentsQuery(caller.Sub, caller.WorkspaceSlug, input.Query, new SearchFilters(input.ProjectId));
        var found = await Services.Mediator.Send(query, cancellationToken);
        var related = await Services.Mediator.Send(query with { Related = true }, cancellationToken);
        var list = found.Hits.Concat(related.Hits).DistinctBy(h => h.DocumentId)
            .Select(h => new Hit(h.DocumentId, h.ProjectId, h.Title, PlainSnippet(h.SnippetHtml), h.UpdatedAt)).ToList();
        return FitList(list, input.Limit ?? DefaultLimit, (items, cut) => new { hits = items, truncated = cut });
    }

    /// <summary>A snippet's HTML (only <c>&lt;mark&gt;</c> tags, the rest encoded) as plain text, at most 300 characters.</summary>
    public static string PlainSnippet(string html)
    {
        var text = WebUtility.HtmlDecode(html.Replace("<mark>", string.Empty, StringComparison.Ordinal)
            .Replace("</mark>", string.Empty, StringComparison.Ordinal));
        return text.Length <= MaxSnippetLength ? text : text[..(char.IsHighSurrogate(text[MaxSnippetLength - 1]) ? MaxSnippetLength - 1 : MaxSnippetLength)];
    }
}

/// <summary><c>list_documents</c>: the workspace's documents, most recently edited first, a page at a time (C26.2).</summary>
public sealed class ListDocumentsTool(ToolServices services) : ArxticTool<ListDocumentsTool.Input>(services)
{
    public sealed record Input(Guid? ProjectId, string? Cursor, int? Limit);

    public sealed record Summary(
        Guid Id, Guid ProjectId, string Title, DateTime UpdatedAt, DateTime? LastEditedAt, int LiveSectionCount, int ChangesWaiting,
        int StaleSections, Review? Review);

    /// <summary>Where a reviewed document stands (C12.2): no names, only the state and its dates.</summary>
    public sealed record Review(ReviewState State, DateTime DueAt, DateTime? VerifiedAt, bool ChangedSinceVerified)
    {
        public static Review? From(DocumentReviewView? view) =>
            view is null ? null : new(view.State, view.DueAt, view.VerifiedAt, view.ChangedSinceVerified);
    }

    public const int MaxLimit = 50;

    private static readonly JsonElement InputJson = Root(Obj(
        Opt("projectId", Id("Only this project's documents")),
        Opt("cursor", Str("nextCursor from the previous page", maxLength: 200)),
        Opt("limit", Int(1, MaxLimit, $"At most this many documents (default {MaxLimit})"))));

    private static readonly JsonElement OutputJson = Root(Obj(
        Req("documents", List(Obj(
            Req("id", Id()),
            Req("projectId", Id()),
            Req("title", Str()),
            Req("updatedAt", Timestamp()),
            Req("lastEditedAt", OrNull(Timestamp())),
            Req("liveSectionCount", Count()),
            Req("changesWaiting", Count("Pending suggestions")),
            Req("staleSections", Count()),
            Req("review", OrNull(Obj(
                "Whether someone verified that the document is still right: null unless it has an owner or was verified",
                Req("state", OneOf(ToolShapes.Names<ReviewState>(), "Verified, Due (verify it now) or Overdue (a week past due)")),
                Req("dueAt", Timestamp("When it is next due for review")),
                Req("verifiedAt", OrNull(Timestamp())),
                Req("changedSinceVerified", Bool("People edited its text after the last verification")))))), maxItems: MaxLimit)),
        Req("nextCursor", OrNull(Str()))));

    public override string Name => "list_documents";
    public override string Description =>
        "Lists the workspace's documents (not those in the trash), most recently edited first, at most 50 a page, each with its review state when it has one. Pass nextCursor to get the next page.";
    public override ToolScope Scope => ToolScope.Read;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        static object Shape(ListPage<Summary> page) => new { documents = page.Items, nextCursor = page.NextCursor };
        var page = await FitPageAsync(input.Limit ?? MaxLimit, async limit =>
        {
            var documents = await Services.Mediator.Send(
                new PageDocumentsQuery(caller.Sub, caller.WorkspaceSlug, input.ProjectId, input.Cursor, limit), cancellationToken);
            return documents.Select(d => new Summary(
                d.Id, d.ProjectId, d.Title, d.UpdatedAt, d.LastEditedAt, d.LiveSectionCount, d.ChangesWaiting, d.StaleSections, Review.From(d.Review)));
        }, Shape) ?? throw new InvalidOperationException("A document's summary is larger than an answer may be.");
        return new ToolOutput(Shape(page), NextCursor: page.NextCursor);
    }
}

/// <summary><c>list_suggestions</c>: a document's suggestions, newest first (C26.2). Pending ones need Comment level.</summary>
public sealed class ListSuggestionsTool(ToolServices services) : ArxticTool<ListSuggestionsTool.Input>(services)
{
    public sealed record Input(Guid DocumentId, SuggestionStatus? Status);

    public const int MaxSuggestions = 100;

    private static readonly JsonElement InputJson = Root(Obj(
        Req("documentId", Id()),
        Opt("status", OneOf(ToolShapes.Names<SuggestionStatus>(), "Only suggestions with this status"))));

    private static readonly JsonElement OutputJson = Root(Obj(
        Req("suggestions", List(ToolShapes.Suggestion(), maxItems: MaxSuggestions)),
        Req("truncated", Bool())));

    public override string Name => "list_suggestions";
    public override string Description =>
        "Lists a document's suggestions (changes waiting for review, and resolved ones), newest first, at most 100. People who can only view the document see resolved ones only.";
    public override ToolScope Scope => ToolScope.Read;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        var list = await Services.Mediator.Send(
            new ListSuggestionsQuery(caller.Sub, caller.WorkspaceSlug, input.DocumentId, input.Status), cancellationToken);
        static object Shape(IReadOnlyList<ToolSuggestion> items, bool cut) => new { suggestions = items, truncated = cut };
        var all = list.Select(v => ToolSuggestion.From(v, caller.IsConnector)).ToList();
        // The longest texts make room first, so that no suggestion is left out for another one's text.
        var shown = TextLimits.Select(limit => all.Select(s => s.WithTextsUpTo(limit)).ToList())
            .FirstOrDefault(items => FitCount(items, MaxSuggestions, Shape) == Math.Min(items.Count, MaxSuggestions));
        return FitList(shown ?? all.Select(s => s.WithTextsUpTo(0)).ToList(), MaxSuggestions, Shape);
    }

    private static readonly int[] TextLimits = [int.MaxValue, 20_000, 2_000];
}

/// <summary><c>list_comments</c>: a document's comment threads, a page at a time (C26.2); needs Comment level.</summary>
public sealed class ListCommentsTool(ToolServices services) : ArxticTool<ListCommentsTool.Input>(services)
{
    public sealed record Input(Guid DocumentId, CommentThreadFilter? Status, string? Cursor);

    public const int MaxThreads = 100;

    private static readonly JsonElement InputJson = Root(Obj(
        Req("documentId", Id()),
        Opt("status", OneOf(ToolShapes.Names<CommentThreadFilter>(), "Open, Resolved or All (the default)")),
        Opt("cursor", Str("nextCursor from the previous page", maxLength: 200))));

    private static readonly JsonElement OutputJson = Root(Obj(
        Req("threads", List(ToolShapes.Thread(), maxItems: MaxThreads)),
        Req("nextCursor", OrNull(Str())),
        Req("truncated", Bool())));

    public override string Name => "list_comments";
    public override string Description =>
        "Lists a document's comment threads with their comments, most recent activity first, at most 100 a page. Pass nextCursor until null. For oversized threads merge replies by thread ID and concatenate repeated comment bodies by ID. Needs Comment access.";
    public override ToolScope Scope => ToolScope.Read;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        // A thread too long for one answer comes in parts. Its cursor is the list's before the thread, the thread, and
        // the comment and character to go on from; the thread must still be the next one.
        var cursor = input.Cursor;
        Guid? resumed = null;
        int offset = 0, bodyOffset = 0;
        if (cursor?.Contains('.') == true)
        {
            var parts = cursor.Split('.');
            if (parts.Length != 4 || !Guid.TryParseExact(parts[1], "N", out var id) ||
                !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out offset) ||
                !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out bodyOffset))
                throw new ToolException(ToolErrors.InvalidInput, "Use the nextCursor returned by list_comments.");
            cursor = parts[0].Length == 0 ? null : parts[0];
            resumed = id;
        }
        async Task<ListPage<ToolThread>> PageAsync(int limit) =>
            (await Services.Mediator.Send(new ListCommentThreadsQuery(
                caller.Sub, caller.WorkspaceSlug, input.DocumentId, input.Status ?? CommentThreadFilter.All, cursor, limit), cancellationToken))
            .Select(ToolThread.From);
        static object Whole(ListPage<ToolThread> page) => new { threads = page.Items, nextCursor = page.NextCursor, truncated = false };

        if (resumed is null && await FitPageAsync(MaxThreads, PageAsync, Whole) is { } whole)
            return new ToolOutput(Whole(whole), NextCursor: whole.NextCursor);

        var single = await PageAsync(1);
        if (single.Items.Count == 0 || (resumed is { } expected && single.Items[0].Id != expected))
            throw new ToolException(ToolErrors.Conflict, "The thread list changed. Restart list_comments.");
        var thread = single.Items[0];
        if (offset >= thread.Comments.Count || bodyOffset > thread.Comments[offset].Body.Length)
            throw new ToolException(ToolErrors.InvalidInput, "Use the nextCursor returned by list_comments.");
        var remaining = thread.Comments.Skip(offset).ToList();
        if (bodyOffset > 0)
        {
            var text = remaining[0].Body;
            if (bodyOffset == text.Length || char.IsLowSurrogate(text[bodyOffset]))
                throw new ToolException(ToolErrors.InvalidInput, "Use the nextCursor returned by list_comments.");
            remaining[0] = remaining[0] with { Body = text[bodyOffset..] };
        }
        string Resume(int comment, int character) => FormattableString.Invariant($"{cursor}.{thread.Id:N}.{comment}.{character}");
        object Partial(IReadOnlyList<ToolComment> comments, string? next) =>
            new { threads = new[] { thread with { Comments = comments } }, nextCursor = next, truncated = true };
        var fit = FitCount(remaining, remaining.Count,
            (items, cut) => Partial(items, cut ? Resume(offset + items.Count, 0) : single.NextCursor));
        if (fit > 0)
        {
            var next = fit < remaining.Count ? Resume(offset + fit, 0) : single.NextCursor;
            return new ToolOutput(Partial(remaining.Take(fit).ToList(), next), Truncated: true, NextCursor: next);
        }

        // One heavily escaped comment can exceed even an otherwise empty page. Omit the
        // anchor on this fragment and allow six bytes per UTF-16 unit in each JSON copy.
        thread = thread with { Anchor = null };
        var first = remaining[0];
        var overhead = JsonSize(Partial([first with { Body = "" }], Resume(offset, int.MaxValue)));
        var take = Math.Min(first.Body.Length, (MaxResultBytes - overhead) / 12);
        if (take > 0 && char.IsHighSurrogate(first.Body[take - 1])) take--;
        if (take <= 0 && first.Body.Length > 0)
            throw new ToolException(ToolErrors.Internal, "Comment metadata exceeds the response limit.");
        var continuation = take < first.Body.Length ? Resume(offset, bodyOffset + take)
            : remaining.Count > 1 ? Resume(offset + 1, 0) : single.NextCursor;
        return new ToolOutput(Partial([first with { Body = first.Body[..take] }], continuation),
            Truncated: true, NextCursor: continuation);
    }
}

/// <summary><c>section_status</c>: a live section and its last five runs (C26.2).</summary>
public sealed class SectionStatusTool(ToolServices services) : ArxticTool<SectionStatusTool.Input>(services)
{
    public sealed record Input(Guid SectionId);

    public const int Runs = 5;

    private static readonly JsonElement InputJson = Root(Obj(Req("sectionId", Id())));

    private static readonly JsonElement OutputJson = Root(Obj(
        Req("section", ToolShapes.Section()),
        Req("runs", List(ToolShapes.Run(), maxItems: Runs))));

    public override string Name => "section_status";
    public override string Description =>
        "Shows a live section: its instruction, inputs, rhythm, state (up to date, changes waiting, stale, running, failing) and its last five runs.";
    public override ToolScope Scope => ToolScope.Read;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        var section = await Services.Mediator.Send(new GetLiveSectionQuery(caller.Sub, caller.WorkspaceSlug, input.SectionId), cancellationToken);
        var runs = await Services.Mediator.Send(new ListSectionRunsQuery(caller.Sub, caller.WorkspaceSlug, input.SectionId), cancellationToken);
        // An upstream error may contain the request URL or diagnostics. The run status still explains a failure.
        return new ToolOutput(new
        {
            section = ToolSection.From(section, caller.IsConnector),
            runs = runs.Take(Runs).Select(run => caller.IsConnector ? run with { Error = null } : run).ToList()
        });
    }
}

/// <summary>
/// <c>list_sources</c>: a project's sources, or those of a document's project (C26.2: the assistant's step schema
/// names it, and <c>create_live_section</c> needs source IDs). Connection settings are never shown.
/// </summary>
public sealed class ListSourcesTool(ToolServices services) : ArxticTool<ListSourcesTool.Input>(services)
{
    public sealed record Input(Guid? ProjectId, Guid? DocumentId);

    public const int MaxSources = 100;

    private static readonly JsonElement InputJson = Root(Obj(
        Opt("projectId", Id("The project whose sources to list")),
        Opt("documentId", Id("Or: the document whose project's sources to list"))));

    private static readonly JsonElement OutputJson = Root(Obj(
        Req("sources", List(ToolShapes.Source(), maxItems: MaxSources)),
        Req("truncated", Bool())));

    public override string Name => "list_sources";
    public override string Description =>
        "Lists the sources (web pages, feeds, repositories, notes) of a project, or of a document's project, at most 100. Give projectId or documentId.";
    public override ToolScope Scope => ToolScope.Read;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        Guid projectId;
        if (input.ProjectId is { } project && input.DocumentId is null)
            projectId = project;
        else if (input.DocumentId is { } documentId && input.ProjectId is null)
            projectId = (await Services.Mediator.Send(new GetDocumentQuery(caller.Sub, caller.WorkspaceSlug, documentId), cancellationToken)).ProjectId;
        else if (input.ProjectId is null)
            throw new ToolException(ToolErrors.InvalidInput, "input: give projectId or documentId");
        else
            throw new ToolException(ToolErrors.InvalidInput, "input: give projectId or documentId, not both");
        await ToolAccess.RequireProjectAsync(Services, caller, projectId, WorkspacePermission.Read, cancellationToken);
        var sources = await Services.Mediator.Send(new ListSourcesByProjectQuery(projectId, caller.Sub), cancellationToken);
        return FitList(sources.Select(s => ToolSource.From(s, caller.IsConnector)).ToList(), MaxSources, (items, cut) => new { sources = items, truncated = cut });
    }
}
