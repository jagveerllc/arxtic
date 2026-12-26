using System.Text.Json;
using Arxtic.Application.Documents.Versions;
using Arxtic.Application.LiveSections.Templates;
using Arxtic.Application.Projects.Commands;
using Arxtic.Domain.Sources;
using static Jagveer.Platform.Runtime.Tools.ToolSchema;

namespace Arxtic.Application.Tools;

/// <summary>Use the same workspace lock, role and project limits as creating a project in the app.</summary>
public sealed class CreateProjectTool(ToolServices services) : ArxticTool<CreateProjectTool.Input>(services)
{
    public sealed record Input(string Name, string? Description);

    public override string Name => "create_project";
    public override string Description =>
        "Creates a project in this workspace. Check list_projects first. Use the returned projectId to create documents.";
    public override ToolScope Scope => ToolScope.Apply;
    public override JsonElement InputSchema { get; } = Root(Obj(
        Req("name", Str(maxLength: 200, minLength: 1)), Opt("description", Str(maxLength: 2000))));
    public override JsonElement OutputSchema { get; } = Root(Obj(Req("projectId", Id()), Req("name", Str())));

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        var project = await Services.Mediator.Send(
            new CreateProjectCommand(caller.Sub, caller.WorkspaceSlug, input.Name, input.Description), cancellationToken);
        return new ToolOutput(new { projectId = project.Id, project.Name });
    }
}

/// <summary>Only built-ins that accept public web pages and feeds, never private defaults or credential fields.</summary>
public sealed class ListTemplatesTool(ToolServices services, TemplateCatalog catalog) : ArxticTool<ListTemplatesTool.Input>(services)
{
    public sealed record Input;

    public override string Name => "list_templates";
    public override string Description =>
        "Lists built-in live document templates for web pages and feeds. For create_document use templateKey and " +
        "inputs keyed by slot, each with a config object containing the listed fields. Never supply credentials.";
    public override ToolScope Scope => ToolScope.Read;
    public override IReadOnlyList<ToolClient> Clients => [ToolClient.Mcp];
    public override JsonElement InputSchema { get; } = Root(Obj());
    public override JsonElement OutputSchema { get; } = Root(Obj(
        Req("templates", List(Obj(Req("templateKey", Str()), Req("name", Str()), Req("description", Str()),
            Req("inputs", List(Obj(Req("slot", Str()), Req("label", Str()), Req("connector", Str()), Req("fields", List(Str())),
                Req("optional", Bool()))))))),
        Req("truncated", Bool())));

    public static bool IsPublicTemplate(DocumentTemplate template) =>
        template.Slots.All(slot => slot.Connector is ConnectorType.WebPage or ConnectorType.Rss);

    // Templates normally accept source IDs, connector overrides and credential-bearing configs. A connection
    // can only fill the public URL fields named by a built-in. Never trust an untyped inputs object wholesale.
    internal static void RequirePublicInputs(DocumentTemplate? template, JsonElement? inputs)
    {
        if (template is null || !IsPublicTemplate(template) || inputs is not { ValueKind: JsonValueKind.Object } values)
            throw new ToolException(ToolErrors.InvalidInput, "Choose a template from list_templates and supply its public URL inputs.");
        foreach (var input in values.EnumerateObject())
        {
            var slot = template.Slots.FirstOrDefault(s => s.Slot == input.Name);
            if (slot is null || input.Value.ValueKind != JsonValueKind.Object ||
                input.Value.EnumerateObject().Count() != 1 || !input.Value.TryGetProperty("config", out var config) ||
                config.ValueKind != JsonValueKind.Object || config.EnumerateObject().Count() != 1 ||
                !config.TryGetProperty(slot.Connector == ConnectorType.Rss ? "feedUrl" : "url", out var url) ||
                url.ValueKind != JsonValueKind.String)
                throw new ToolException(ToolErrors.InvalidInput, "Each template slot takes a config object with only its public URL field.");
            AddSourceTool.RequirePublicUrl(url.GetString());
        }
    }

    protected override Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        var templates = catalog.All.Where(IsPublicTemplate).Select(t => new
        {
            templateKey = t.Key, t.Name, t.Description,
            inputs = t.Slots.Select(s => new { s.Slot, s.Label, s.Connector, fields = s.Fields ?? [], s.Optional })
        }).ToList();
        return Task.FromResult(FitList(templates, 100, (items, cut) => new { templates = items, truncated = cut }));
    }
}

public sealed class ListVersionsTool(ToolServices services) : ArxticTool<ListVersionsTool.Input>(services)
{
    public sealed record Input(Guid DocumentId, int? BeforeNumber);

    public override string Name => "list_versions";
    public override string Description =>
        "Lists document history newest first. Use read_version for accepted Markdown. To continue, pass the last number as beforeNumber.";
    public override ToolScope Scope => ToolScope.Read;
    public override IReadOnlyList<ToolClient> Clients => [ToolClient.Mcp];
    public override JsonElement InputSchema { get; } = Root(Obj(Req("documentId", Id()), Opt("beforeNumber", Int(1, int.MaxValue))));
    public override JsonElement OutputSchema { get; } = Root(Obj(
        Req("versions", List(Obj(Req("versionId", Id()), Req("number", Count()), Req("createdAt", Timestamp()),
            Req("reason", Str()), Req("name", OrNull(Str()))))),
        Req("truncated", Bool())));

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        var versions = await Services.Mediator.Send(
            new ListVersionSummariesQuery(caller.Sub, caller.WorkspaceSlug, input.DocumentId, input.BeforeNumber), cancellationToken);
        return FitList(versions, ListVersionSummariesQuery.PageSize, (items, cut) => new { versions = items, truncated = cut });
    }
}

public sealed class ReadVersionTool(ToolServices services) : ArxticTool<ReadVersionTool.Input>(services)
{
    public sealed record Input(Guid DocumentId, Guid VersionId, int? Offset);

    public override string Name => "read_version";
    public override string Description =>
        "Reads accepted Markdown from an earlier version. Continue with nextOffset as offset. Use read_document for the current blocks before editing.";
    public override ToolScope Scope => ToolScope.Read;
    public override IReadOnlyList<ToolClient> Clients => [ToolClient.Mcp];
    public override JsonElement InputSchema { get; } = Root(Obj(
        Req("documentId", Id()), Req("versionId", Id()), Opt("offset", Count())));
    public override JsonElement OutputSchema { get; } = Root(Obj(
        Req("documentId", Id()), Req("versionId", Id()), Req("number", Count()), Req("markdown", Str()), Req("nextOffset", OrNull(Count()))));

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        var view = await Services.Mediator.Send(
            new GetVersionQuery(caller.Sub, caller.WorkspaceSlug, input.DocumentId, input.VersionId), cancellationToken);
        var start = input.Offset ?? 0;
        var text = view.Markdown;
        if (start > text.Length || start < text.Length && char.IsLowSurrogate(text[start]))
            throw new ToolException(ToolErrors.InvalidInput, "Use the nextOffset returned by read_version.");
        // A UTF-16 code unit may expand to six bytes when JSON-escaped. Account for the text copy too.
        var end = start + Math.Min(text.Length - start, (MaxResultBytes - 1024) / 12);
        if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
        int? nextOffset = end < text.Length ? end : null;
        return new ToolOutput(new { input.DocumentId, input.VersionId, view.Version.Number, markdown = text[start..end], nextOffset },
            Truncated: nextOffset.HasValue);
    }
}
