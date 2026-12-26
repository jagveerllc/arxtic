using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Commands;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.LiveSections.Templates;
using Arxtic.Domain.Documents;
using static Jagveer.Platform.Runtime.Tools.ToolSchema;

namespace Arxtic.Application.Tools;

/// <summary>The edits <c>propose_edits</c> and <c>apply_edits</c> take, and what they answer (C26.2).</summary>
public static class EditShapes
{
    public const int MaxCitations = 10;
    public const int MaxQuoteLength = 500;

    public sealed record EditInput(string Op, string Block, string? Markdown, string? BaseHash, IReadOnlyList<CitationInput>? Citations);

    public sealed record CitationInput(Guid? SourceId, Guid? SectionId, string? Url, string Quote);

    public sealed record Input(Guid DocumentId, Guid? SectionId, string Summary, IReadOnlyList<EditInput> Edits);

    public static JsonObject Edits() => List(Obj(
        Req("op", OneOf(CollabPatchEdit.Ops, "replace or delete a block, or insert new blocks before or after one")),
        Req("block", Str("The block's ID from read_document (for an insert, the block to insert next to)", maxLength: 100, minLength: 1)),
        Opt("markdown", Str("The new Markdown (one or more blocks); not for delete. At most 64 KiB")),
        Opt("baseHash", Str("The block's hash from read_document: required for replace and delete", maxLength: 128)),
        Opt("citations", List(Obj(
            Opt("sourceId", Id("A source of the workspace")),
            Opt("sectionId", Id("A live section of the workspace")),
            Opt("url", Str("A web address (shown unverified)", maxLength: 2048)),
            Req("quote", Str("The exact passage that supports the edit", maxLength: MaxQuoteLength, minLength: 1))),
            maxItems: MaxCitations, description: "What supports the edit: give one of sourceId, sectionId or url with each quote"))),
        minItems: 1, maxItems: CollabPatchRequest.MaxEdits);

    public static JsonObject InputSchema() => Obj(
        Req("documentId", Id()),
        Opt("sectionId", Id("Edit inside this live section; leave it out (or null) to edit the blocks outside live sections")),
        Req("summary", Str("What the edits do, for the person reviewing them", maxLength: Domain.LiveSections.Suggestion.MaxSummaryLength)),
        Req("edits", Edits()));

    public static JsonObject OutputSchema(bool direct)
    {
        var properties = new List<Property>
        {
            Req("suggestionId", OrNull(Id("The suggestion holding the edits; null when none reached the document"))),
            Req("applied", List(Count(), description: "The edits (by index) that went in")),
            Req("conflicts", List(Obj(Req("edit", Count()), Req("reason", Str())),
                description: "Edits the document refused: pending-suggestion (another suggestion holds the block), hash-mismatch (it changed: read it again), missing-block, outside-section, section-node")),
            Req("dropped", List(Obj(Req("edit", Count()), Req("reason", Str())), description: "Edits that were never sent (C8 reasons)")),
            Req("flagged", List(Obj(Req("edit", Count()), Req("reasons", List(Str()))), description: "Edits shown with a warning (C8 reasons)"))
        };
        if (direct)
        {
            properties.Add(Req("versions", OrNull(Obj(
                Req("before", Obj(Req("id", Id()), Req("number", Count()))),
                Req("after", Obj(Req("id", Id()), Req("number", Count())))))));
            properties.Add(Req("suggestedInstead", Bool("Flagged edits or a large deletion: everything was suggested instead")));
        }
        return Obj([.. properties]);
    }

    /// <exception cref="ToolException">A citation that doesn't name exactly one thing, or a web address that isn't one.</exception>
    public static EditProposal ToProposal(Guid documentId, Guid? sectionId, string summary, IReadOnlyList<EditInput> edits) =>
        new(documentId, sectionId, summary, edits.Select((e, i) =>
        {
            if (!PatchOps.TryParse(e.Op, out var op))
                throw new ToolException(ToolErrors.InvalidInput, $"input.edits[{i}].op: unknown op");
            return new ProposedEdit(op, e.Block, e.Markdown, e.BaseHash, (e.Citations ?? []).Select((c, j) => Citation(c, $"input.edits[{i}].citations[{j}]")).ToList());
        }).ToList());

    private static PatchCitation Citation(CitationInput citation, string path)
    {
        var named = (citation.SourceId is null ? 0 : 1) + (citation.SectionId is null ? 0 : 1) + (citation.Url is null ? 0 : 1);
        if (named != 1)
            throw new ToolException(ToolErrors.InvalidInput, $"{path}: give one of sourceId, sectionId or url");
        if (citation.Url is { } url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                throw new ToolException(ToolErrors.InvalidInput, $"{path}.url: must be an http(s) address");
            return PatchCitation.OfUrl(uri.AbsoluteUri, citation.Quote);
        }
        return new PatchCitation((citation.SourceId ?? citation.SectionId)!.Value.ToString(), citation.Quote);
    }

    public static object Output(ProposalResult result, bool direct) => direct
        ? new
        {
            suggestionId = result.SuggestionId,
            applied = result.Applied,
            conflicts = result.Conflicts.Select(c => new { edit = c.Edit, reason = c.Reason }),
            dropped = result.Dropped.Select(d => new { edit = d.Edit, reason = d.Reason }),
            flagged = result.Flagged.Select(f => new { edit = f.Edit, reasons = f.Reasons }),
            versions = result.Versions is { } v
                ? new { before = new { id = v.Before.Id, number = v.Before.Number }, after = new { id = v.After.Id, number = v.After.Number } }
                : null,
            suggestedInstead = result.SuggestedInstead
        }
        : new
        {
            suggestionId = result.SuggestionId,
            applied = result.Applied,
            conflicts = result.Conflicts.Select(c => new { edit = c.Edit, reason = c.Reason }),
            dropped = result.Dropped.Select(d => new { edit = d.Edit, reason = d.Reason }),
            flagged = result.Flagged.Select(f => new { edit = f.Edit, reasons = f.Reasons })
        };

    /// <summary>The author mode of a caller's edits: the assistant's, or an agent's.</summary>
    public static PatchAuthor AuthorOf(ToolCaller caller) => caller.Client == ToolClient.Assistant ? PatchAuthor.Assistant : PatchAuthor.Agent;
}

/// <summary>
/// <c>propose_edits</c> (C26.2): block edits as one suggestion for a person to review, through <see cref="EditProposer"/>.
/// </summary>
public sealed class ProposeEditsTool(ToolServices services, EditProposer proposer) : ArxticTool<EditShapes.Input>(services)
{
    private static readonly JsonElement InputJson = Root(EditShapes.InputSchema());
    private static readonly JsonElement OutputJson = Root(EditShapes.OutputSchema(direct: false));

    public override string Name => "propose_edits";
    public override string Description =>
        "Proposes edits to a document as one suggestion that a person accepts or rejects. Edit blocks by the IDs read_document gives; " +
        "replace and delete need the block's hash. Without sectionId, only blocks outside live sections can be edited (you may insert next to a live section); " +
        "with it, only that section's. Cite sources by ID with the exact passage. A block that already holds another pending suggestion can't be edited.";
    public override ToolScope Scope => ToolScope.Suggest;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, EditShapes.Input input, CancellationToken cancellationToken)
    {
        var result = await proposer.ProposeAsync(caller, EditShapes.AuthorOf(caller),
            EditShapes.ToProposal(input.DocumentId, input.SectionId, input.Summary, input.Edits), direct: false, cancellationToken);
        return new ToolOutput(EditShapes.Output(result, direct: false));
    }
}

/// <summary>
/// <c>apply_edits</c> (C26.2): the same edits applied directly, for keys with <c>apply</c>. Flagged edits or a large
/// deletion become a suggestion instead (C8's guardrails), and <c>suggestedInstead</c> says so.
/// </summary>
public sealed class ApplyEditsTool(ToolServices services, EditProposer proposer) : ArxticTool<EditShapes.Input>(services)
{
    private static readonly JsonElement InputJson = Root(EditShapes.InputSchema());
    private static readonly JsonElement OutputJson = Root(EditShapes.OutputSchema(direct: true));

    public override string Name => "apply_edits";
    public override string Description =>
        "Applies edits to a document directly (as propose_edits takes them). Edits with a warning (an unverified quote, an unsupported figure or link), " +
        "or that remove too much of the section or document, become a suggestion instead (suggestedInstead). History shows them as yours.";
    public override ToolScope Scope => ToolScope.Apply;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, EditShapes.Input input, CancellationToken cancellationToken)
    {
        var result = await proposer.ProposeAsync(caller, PatchAuthor.Agent,
            EditShapes.ToProposal(input.DocumentId, input.SectionId, input.Summary, input.Edits), direct: true, cancellationToken);
        return new ToolOutput(EditShapes.Output(result, direct: true));
    }
}

/// <summary>
/// <c>create_document</c> (C26.2): a new document in a project. Its Markdown goes in as a suggestion (<c>suggest</c>),
/// or directly with <c>apply</c>; a template needs both <c>manage</c> and <c>apply</c>.
/// </summary>
public sealed class CreateDocumentTool(ToolServices services, EditProposer proposer, ICollabClient collab, TemplateCatalog templates) : ArxticTool<CreateDocumentTool.Input>(services)
{
    public sealed record Input(Guid ProjectId, string Title, string? Markdown, string? TemplateKey, JsonElement? Inputs, string? Timezone);

    private static readonly JsonElement InputJson = Root(Obj(
        Req("projectId", Id()),
        Req("title", Str(maxLength: Document.MaxTitleLength, minLength: 1)),
        Opt("markdown", Str("The content. As a suggestion (without the apply scope) at most 64 KiB")),
        Opt("templateKey", Str("A built-in template instead of Markdown (needs manage and apply)", maxLength: Document.MaxTemplateKeyLength)),
        Opt("inputs", AnyObj("The template's inputs")),
        Opt("timezone", Str("The IANA time zone of the template's section rhythms", maxLength: 100))));

    private static readonly JsonElement OutputJson = Root(Obj(
        Req("documentId", Id()),
        Req("suggestionId", OrNull(Id("The suggestion holding the content, when it went in as one"))),
        Opt("partial", Bool()), Opt("recovery", Str())));

    public override string Name => "create_document";
    public override string Description =>
        "Creates a document in a project, from Markdown or a built-in template. With the apply scope the Markdown is its content; " +
        "otherwise the document starts empty and the Markdown waits as a suggestion. A template needs both manage and apply. If partial is true, follow recovery on this document instead of creating another.";
    public override ToolScope Scope => ToolScope.Suggest;
    public override bool Allows(ToolScope scopes) => (scopes & (ToolScope.Suggest | ToolScope.Apply)) != 0;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        await ToolAccess.RequireProjectAsync(Services, caller, input.ProjectId, Domain.Workspaces.WorkspacePermission.EditContent, cancellationToken);
        if (input.TemplateKey is { } templateKey)
        {
            if (!caller.Scopes.HasFlag(ToolScope.Manage))
                throw new ToolException(ToolErrors.InsufficientScope, "A document from a template needs the manage scope.");
            if (!caller.Scopes.HasFlag(ToolScope.Apply))
                throw new ToolException(ToolErrors.InsufficientScope, "Live templates write directly and need the apply scope.");
            if (caller.IsConnector)
                ListTemplatesTool.RequirePublicInputs(templates.Find(templateKey), input.Inputs);
            if (input.Markdown is not null)
                throw new ToolException(ToolErrors.InvalidInput, "input: give markdown or templateKey, not both");
            var fromTemplate = await Services.Mediator.Send(new CreateDocumentCommand(caller.Sub, caller.WorkspaceSlug, input.ProjectId, input.Title,
                new CreateDocumentContent(null, templateKey, input.Inputs, input.Timezone)), cancellationToken);
            return new ToolOutput(new { documentId = fromTemplate.Id, suggestionId = (Guid?)null });
        }

        var markdown = string.IsNullOrWhiteSpace(input.Markdown) ? null : input.Markdown;
        if (markdown is not null && caller.Scopes.HasFlag(ToolScope.Apply))
        {
            var created = await Services.Mediator.Send(new CreateDocumentCommand(caller.Sub, caller.WorkspaceSlug, input.ProjectId, input.Title,
                new CreateDocumentContent(markdown, null, null)), cancellationToken);
            return new ToolOutput(new { documentId = created.Id, suggestionId = (Guid?)null });
        }
        if (markdown is not null && System.Text.Encoding.UTF8.GetByteCount(markdown) > CollabPatchRequest.MaxEditMarkdownBytes)
            throw new ToolException(ToolErrors.InvalidInput,
                $"input.markdown: as a suggestion at most {CollabPatchRequest.MaxEditMarkdownBytes / 1024} KiB; with the apply scope it can be longer");

        // Empty, then the content as one suggestion replacing its empty paragraph (C28.4's draft, for agents too).
        var document = await Services.Mediator.Send(
            new CreateDocumentCommand(caller.Sub, caller.WorkspaceSlug, input.ProjectId, input.Title, null), cancellationToken);
        if (markdown is null)
            return new ToolOutput(new { documentId = document.Id, suggestionId = (Guid?)null });
        // Creation committed. Never tell the caller to repeat it if the second operation failed
        // or its reply was lost. Read back first, since the suggestion might already be there.
        ToolOutput Partial() => new(new
        {
            documentId = document.Id,
            suggestionId = (Guid?)null,
            partial = true,
            recovery = "Document created. Check read_document and list_suggestions on this ID. If the content is missing, use propose_edits on this document. Do not create another."
        });
        try
        {
            var projection = await collab.GetProjectionAsync(document.Id, cancellationToken);
            if (projection.Blocks is not [{ SectionId: null, Text.Length: 0 } first])
                return Partial();
            var result = await proposer.ProposeAsync(caller, EditShapes.AuthorOf(caller), new EditProposal(document.Id, null, $"Content for \"{Cut(input.Title)}\"",
                [new ProposedEdit(PatchOp.Replace, first.Id, markdown, first.Hash, [])]), direct: false, cancellationToken);
            return result.SuggestionId is null ? Partial() : new ToolOutput(new { documentId = document.Id, suggestionId = result.SuggestionId });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Services.Logger.LogWarning("Document {DocumentId} created but suggestion was not confirmed ({Error})", document.Id, ex.GetType().Name);
            return Partial();
        }
    }

    private static string Cut(string title) => title.Length <= 200 ? title : title[..200];
}

/// <summary>
/// <c>accept_suggestion</c> and <c>reject_suggestion</c> (C26.2): resolve a suggestion, or some of its blocks. An agent's
/// or the assistant's suggestion the guardrails flagged is never accepted here (<c>needs-person</c>), only rejected.
/// </summary>
public sealed class ResolveSuggestionTool(ToolServices services, bool accept) : ArxticTool<ResolveSuggestionTool.Input>(services)
{
    public sealed record Input(Guid SuggestionId, IReadOnlyList<string>? Blocks);

    private static readonly JsonElement InputJson = Root(Obj(
        Req("suggestionId", Id()),
        Opt("blocks", List(Str(maxLength: 100, minLength: 1), maxItems: 500, minItems: 1,
            description: "Only its changes on these blocks (the suggestion's blocks from list_suggestions); all of it when left out"))));

    private static readonly JsonElement OutputJson = Root(ToolShapes.Suggestion());

    public override string Name => accept ? "accept_suggestion" : "reject_suggestion";
    public override string Description => accept
        ? "Accepts a pending suggestion, or only its changes on some blocks: its text goes into the document."
        : "Rejects a pending suggestion, or only its changes on some blocks: its text is removed.";
    public override ToolScope Scope => ToolScope.Apply;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        var view = await Services.Mediator.Send(
            new ResolveSuggestionCommand(caller.Sub, caller.WorkspaceSlug, input.SuggestionId, accept, input.Blocks, FromTool: true),
            cancellationToken);
        return new ToolOutput(ToolSuggestion.From(view, caller.IsConnector));
    }
}

public sealed class AcceptSuggestionTool(ToolServices services) : IArxticTool
{
    private readonly ResolveSuggestionTool _tool = new(services, accept: true);
    public string Name => _tool.Name;
    public string Description => _tool.Description;
    public ToolScope Scope => _tool.Scope;
    public JsonElement InputSchema => _tool.InputSchema;
    public JsonElement OutputSchema => _tool.OutputSchema;
    public IReadOnlyList<ToolClient> Clients => _tool.Clients;
    public Task<ToolResult> InvokeAsync(ToolCaller caller, JsonElement input, CancellationToken cancellationToken) => _tool.InvokeAsync(caller, input, cancellationToken);
}

public sealed class RejectSuggestionTool(ToolServices services) : IArxticTool
{
    private readonly ResolveSuggestionTool _tool = new(services, accept: false);
    public string Name => _tool.Name;
    public string Description => _tool.Description;
    public ToolScope Scope => _tool.Scope;
    public JsonElement InputSchema => _tool.InputSchema;
    public JsonElement OutputSchema => _tool.OutputSchema;
    public IReadOnlyList<ToolClient> Clients => _tool.Clients;
    public Task<ToolResult> InvokeAsync(ToolCaller caller, JsonElement input, CancellationToken cancellationToken) => _tool.InvokeAsync(caller, input, cancellationToken);
}
