using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Commands;
using Arxtic.Application.Sources.Commands;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using static Jagveer.Platform.Runtime.Tools.ToolSchema;

namespace Arxtic.Application.Tools;

/// <summary>
/// <c>add_source</c> (C26.2): a web page or feed source in a project. Connectors that hold secrets (GitHub, APIs) aren't
/// offered, so an agent never handles credentials; the address is checked as the API checks it (outbound requests go
/// through its guard).
/// </summary>
public sealed class AddSourceTool(ToolServices services) : ArxticTool<AddSourceTool.Input>(services)
{
    public sealed record Config(string? Url, string? Selector, string? FeedUrl, int? MaxItems);

    public sealed record Input(Guid ProjectId, string Name, string Connector, Config Config, CheckInterval? CheckInterval);

    public static readonly IReadOnlyList<string> Connectors = [nameof(ConnectorType.WebPage), nameof(ConnectorType.Rss)];

    private static readonly JsonElement InputJson = Root(Obj(
        Req("projectId", Id()),
        Req("name", Str(maxLength: 200, minLength: 1)),
        Req("connector", OneOf(Connectors, "WebPage (a page, optionally one part of it) or Rss (a feed)")),
        Req("config", Obj(
            Opt("url", Str("WebPage: the page's http(s) address", maxLength: 2048)),
            Opt("selector", Str("WebPage: a CSS selector for the part to read", maxLength: 500)),
            Opt("feedUrl", Str("Rss: the feed's http(s) address", maxLength: 2048)),
            Opt("maxItems", Int(1, 200, "Rss: the most items read from the feed")))),
        Opt("checkInterval", OneOf(ToolShapes.Names<CheckInterval>(), "How often it is checked (default Daily, or the workspace's floor)"))));

    private static readonly JsonElement OutputJson = Root(ToolShapes.Source());

    public override string Name => "add_source";
    public override string Description =>
        "Adds a source to a project: a web page (config.url, optionally config.selector) or an RSS feed (config.feedUrl). Live sections can then read it.";
    public override ToolScope Scope => ToolScope.Manage;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        await ToolAccess.RequireProjectAsync(Services, caller, input.ProjectId, WorkspacePermission.EditContent, cancellationToken);
        var connector = Enum.Parse<ConnectorType>(input.Connector);
        if (caller.IsConnector)
            RequirePublicUrl(connector == ConnectorType.WebPage ? input.Config.Url : input.Config.FeedUrl);
        object config = connector == ConnectorType.WebPage
            ? new { url = input.Config.Url, selector = input.Config.Selector }
            : new { feedUrl = input.Config.FeedUrl, maxItems = input.Config.MaxItems };
        var source = await Services.Mediator.Send(new CreateSourceCommand(input.ProjectId, connector, input.Name,
            JsonSerializer.Serialize(config, Json), caller.Sub, input.CheckInterval), cancellationToken);
        return new ToolOutput(ToolSource.From(source, caller.IsConnector));
    }

    internal static void RequirePublicUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ToolException(ToolErrors.InvalidInput, "Use a public HTTP(S) URL without credentials or a fragment.");
    }
}

/// <summary>The section settings <c>create_live_section</c> and <c>update_live_section</c> share (C12).</summary>
public static class SectionShapes
{
    public sealed record Rhythm(RhythmKind Kind, string? Time, DayOfWeek? Weekday, string? Timezone);

    public sealed record Input(SectionInputKind Kind, Guid? SourceId, Guid? SectionId, bool? Enabled);

    public static Property[] Settings() =>
    [
        Opt("title", Str(maxLength: LiveSection.MaxTitleLength, minLength: 1)),
        Opt("instruction", Str("What the section keeps current, for the model", maxLength: LiveSection.MaxInstructionLength)),
        Opt("mode", OneOf(ToolShapes.Names<LiveSectionMode>(), "KeepCurrent rewrites it, AddItems adds new entries, Watch only marks it stale")),
        Opt("changes", OneOf(ToolShapes.Names<ChangesMode>(), "AskFirst suggests changes; ApplyAutomatically applies safe ones (needs the apply scope)")),
        Opt("rhythm", Obj(
            Req("kind", OneOf(ToolShapes.Names<RhythmKind>())),
            Opt("time", Str("HH:mm, for Daily and Weekly", maxLength: 5)),
            Opt("weekday", OneOf(ToolShapes.Names<DayOfWeek>(), "For Weekly")),
            Opt("timezone", Str("An IANA time zone (UTC when left out)", maxLength: 100)))),
        Opt("addPosition", OneOf(ToolShapes.Names<AddPosition>(), "AddItems: where new entries go")),
        Opt("inputs", List(Obj(
            Req("kind", OneOf(ToolShapes.Names<SectionInputKind>())),
            Opt("sourceId", Id()),
            Opt("sectionId", Id()),
            Opt("enabled", Bool())), maxItems: LiveSection.MaxInputs, description: "The sources and other sections it reads"))
    ];

    public static RhythmRequest? ToRequest(Rhythm? rhythm) => rhythm is null ? null : new RhythmRequest(rhythm.Kind, rhythm.Time, rhythm.Weekday, rhythm.Timezone);

    public static IReadOnlyList<SectionInputRequest>? ToRequest(IReadOnlyList<Input>? inputs) =>
        inputs?.Select(i => new SectionInputRequest(i.Kind, i.SourceId, i.SectionId, i.Enabled)).ToList();

    /// <summary>Apply automatically lets a section change the document without review: only with the apply scope (C26.2).</summary>
    public static void RequireScopeFor(ToolCaller caller, ChangesMode? changes)
    {
        if (changes == ChangesMode.ApplyAutomatically && !caller.Scopes.HasFlag(ToolScope.Apply))
            throw new ToolException(ToolErrors.InsufficientScope, "A section that applies changes automatically needs the apply scope.");
    }
}

/// <summary>
/// <c>create_live_section</c> (C26.2): a live section around existing top-level blocks (<c>wrapBlocks</c>) or as a new
/// one after a block (<c>afterBlock</c>; at the end without either). With inputs it runs once at once, metered like
/// any run.
/// </summary>
public sealed class CreateLiveSectionTool(ToolServices services) : ArxticTool<CreateLiveSectionTool.Input>(services)
{
    public sealed record Placement(IReadOnlyList<string>? WrapBlocks, string? AfterBlock);

    public sealed record Input(
        Guid DocumentId, string? Title, string? Instruction, LiveSectionMode? Mode, ChangesMode? Changes, SectionShapes.Rhythm? Rhythm,
        AddPosition? AddPosition, IReadOnlyList<SectionShapes.Input>? Inputs, Placement? Placement);

    private static readonly JsonElement InputJson = Root(Obj([
        Req("documentId", Id()),
        .. SectionShapes.Settings(),
        Opt("placement", Obj(
            Opt("wrapBlocks", List(Str(maxLength: 100, minLength: 1), maxItems: 500, minItems: 1,
                description: "Adjacent top-level blocks (outside live sections) to wrap")),
            Opt("afterBlock", Str("A top-level block to insert a new, empty section after", maxLength: 100))))
    ]));

    private static readonly JsonElement OutputJson = Root(ToolShapes.Section());

    public override string Name => "create_live_section";
    public override string Description =>
        "Makes part of a document a live section that keeps itself current from its inputs (sources or other sections): around adjacent " +
        "top-level blocks (placement.wrapBlocks), or as a new section after a block (placement.afterBlock) or at the end.";
    public override ToolScope Scope => ToolScope.Manage;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        SectionShapes.RequireScopeFor(caller, input.Changes);
        if (input.Placement is { WrapBlocks: not null, AfterBlock: not null })
            throw new ToolException(ToolErrors.InvalidInput, "input.placement: give wrapBlocks or afterBlock, not both");
        var section = await Services.Mediator.Send(new CreateLiveSectionCommand(
            caller.Sub, caller.WorkspaceSlug, input.DocumentId, input.Title, input.Instruction, input.Mode, input.Changes,
            SectionShapes.ToRequest(input.Rhythm), input.AddPosition, SectionShapes.ToRequest(input.Inputs),
            input.Placement is null ? null : new SectionPlacementRequest(input.Placement.WrapBlocks, input.Placement.AfterBlock, false)), cancellationToken);
        return new ToolOutput(ToolSection.From(section, caller.IsConnector));
    }
}

/// <summary><c>update_live_section</c> (C26.2): changes a section's settings, pauses or resumes it.</summary>
public sealed class UpdateLiveSectionTool(ToolServices services) : ArxticTool<UpdateLiveSectionTool.Input>(services)
{
    public sealed record Input(
        Guid SectionId, string? Title, string? Instruction, LiveSectionMode? Mode, ChangesMode? Changes, SectionShapes.Rhythm? Rhythm,
        AddPosition? AddPosition, IReadOnlyList<SectionShapes.Input>? Inputs, LiveSectionStatus? Status);

    private static readonly JsonElement InputJson = Root(Obj([
        Req("sectionId", Id()),
        .. SectionShapes.Settings(),
        Opt("status", OneOf([nameof(LiveSectionStatus.Active), nameof(LiveSectionStatus.Paused)], "Pause or resume it"))
    ]));

    private static readonly JsonElement OutputJson = Root(ToolShapes.Section());

    public override string Name => "update_live_section";
    public override string Description =>
        "Changes a live section's title, instruction, mode, how changes are made, rhythm or inputs, or pauses or resumes it. Fields left out stay as they are.";
    public override ToolScope Scope => ToolScope.Manage;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        SectionShapes.RequireScopeFor(caller, input.Changes);
        var section = await Services.Mediator.Send(new UpdateLiveSectionCommand(
            caller.Sub, caller.WorkspaceSlug, input.SectionId, input.Title, input.Instruction, input.Mode, input.Changes,
            SectionShapes.ToRequest(input.Rhythm), input.AddPosition, SectionShapes.ToRequest(input.Inputs), input.Status,
            RequireReview: !caller.Scopes.HasFlag(ToolScope.Apply), FromTool: true), cancellationToken);
        return new ToolOutput(ToolSection.From(section, caller.IsConnector));
    }
}

/// <summary>
/// <c>run_section</c> (C26.2): Update now. Gated and metered exactly as the API's: AI on, the plan's <c>ai</c>, the
/// workspace's daily model calls, and <c>ai_tokens</c> reserved for the person.
/// </summary>
public sealed class RunSectionTool(ToolServices services) : ArxticTool<RunSectionTool.Input>(services)
{
    public sealed record Input(Guid SectionId);

    private static readonly JsonElement InputJson = Root(Obj(Req("sectionId", Id())));

    private static readonly JsonElement OutputJson = Root(Obj(
        Req("jobId", Id("Its progress: section_status shows the run when it ends")),
        Req("followUp", Bool("A run was already going: another follows it"))));

    public override string Name => "run_section";
    public override string Description =>
        "Updates a live section now from its inputs (Update now). It uses the workspace's AI allowance, like Update now in the app.";
    public override ToolScope Scope => ToolScope.Manage;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        var requested = await Services.Mediator.Send(new RunLiveSectionCommand(caller.Sub, caller.WorkspaceSlug, input.SectionId,
            RequireReview: !caller.Scopes.HasFlag(ToolScope.Apply)), cancellationToken);
        return new ToolOutput(new { jobId = requested.JobId, followUp = requested.FollowUp });
    }
}
