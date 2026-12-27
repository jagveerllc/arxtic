using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Duplication;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Sources;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.LiveSections.Templates;

/// <summary>
/// A workspace's own templates (CONTRACTS C14.1). <see cref="SaveAsync"/> makes one from a document: its reader view
/// (the accepted text, without pending suggestions or comments) as ProseMirror JSON, and the live sections that text
/// holds as template sections, keyed by their IDs. Each source those sections read becomes a slot (named after it, its
/// connector, its settings without anything secret as defaults, the plain text ones as the form's fields, and the
/// source itself, which a form offers first); a section read from the same document stays an input, one from another
/// document is left out. The images the text shows from files of the document are copied as files of the workspace,
/// so they outlive the document. <see cref="FindAsync"/> turns a stored one back into a <see cref="DocumentTemplate"/>.
/// </summary>
public sealed class WorkspaceTemplates(
    IWorkspaceTemplateRepository templates,
    ILiveSectionRepository sections,
    ISourceRepository sources,
    DocumentFileCopies fileCopies,
    ICollabClient collab,
    TimeProvider time,
    ILogger<WorkspaceTemplates> logger)
{
    /// <summary>The longest setting a slot shows as a field; longer ones are kept as defaults only.</summary>
    public const int MaxFieldLength = 2000;

    /// <summary>The longest text settings (a note's) a slot keeps for a new source; longer ones are left out.</summary>
    public const int MaxTextLength = 100_000;

    /// <summary>JSON as deep as the collab service's (doc-core nests at most 64 levels, each an object and its array).</summary>
    private static readonly JsonDocumentOptions ContentOptions = new() { MaxDepth = 512 };

    private static readonly JsonSerializerOptions ContentWrite = new() { MaxDepth = 512 };

    /// <summary>The new template, and how many section inputs it left out (sections of other documents).</summary>
    /// <exception cref="ConflictException">The workspace keeps <see cref="WorkspaceTemplate.MaxPerWorkspace"/> already.</exception>
    /// <exception cref="TemplateTooLargeException">The document's content is over <see cref="WorkspaceTemplate.MaxContentBytes"/>.</exception>
    public async Task<(WorkspaceTemplate Template, int LeftOut)> SaveAsync(
        WorkspaceCaller caller, Document document, string name, string? description, CancellationToken cancellationToken)
    {
        if (await templates.CountAsync(caller.Workspace.Id, cancellationToken) >= WorkspaceTemplate.MaxPerWorkspace)
            throw new ConflictException(
                $"This workspace has {WorkspaceTemplate.MaxPerWorkspace} templates already. Delete one before saving another.");

        CollabRender render;
        try
        {
            render = await collab.RenderReaderAsync(document.Id, cancellationToken);
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }
        if (Encoding.UTF8.GetByteCount(render.Content.GetRawText()) > WorkspaceTemplate.MaxContentBytes)
            throw new TemplateTooLargeException();
        var references = DuplicateContent.Read(render.Content);
        // The name and description are checked before anything is copied.
        var template = new WorkspaceTemplate(caller.Workspace.Id, name, description, document.Brief, "{}", "[]", document.Id, caller.User.Id,
            time.GetUtcNow().UtcDateTime);

        // The sections the text holds and that still exist; a node without one is left as plain blocks.
        var rows = (await sections.ListByDocumentAsync(document.Id, cancellationToken)).ToDictionary(s => s.Id);
        var held = references.SectionIds.Where(rows.ContainsKey).Select(id => rows[id]).ToList();
        var (templateSections, leftOut) = await SectionsAsync(held, cancellationToken);

        // Images of the document become files of the workspace; the workspace's own files are shown as they are.
        var toCopy = await fileCopies.PlanAsync(caller, references.FileIds, cancellationToken);
        var copied = new Dictionary<Guid, Guid>();
        foreach (var info in toCopy)
        {
            if (await fileCopies.CopyAsync(caller, info, null, cancellationToken) is { } copy)
                copied[info.Id] = copy.Id;
        }

        // The sections keep their IDs (the refs); only the images change. Files copied for a save that fails after
        // this stay as files of the workspace, like any image inserted from it.
        var content = DuplicateContent.Rewrite(render.Content, held.ToDictionary(s => s.Id, s => s.Id), copied);
        template.SetContent(content.GetRawText(), JsonSerializer.Serialize(templateSections, TemplateCatalog.Json));
        await templates.AddAsync(template, cancellationToken);
        await templates.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Saved document {DocumentId} as template {TemplateId}: {Sections} live sections, {Files} files, {LeftOut} inputs left out",
            document.Id, template.Id, templateSections.Count, copied.Count, leftOut);
        return (template, leftOut);
    }

    /// <summary>The workspace's template with that key (<c>workspace:&lt;id&gt;</c>), or null.</summary>
    public async Task<DocumentTemplate?> FindAsync(Guid workspaceId, string key, CancellationToken cancellationToken)
    {
        if (WorkspaceTemplate.IdFromKey(key) is not { } id || await templates.GetAsync(workspaceId, id, cancellationToken) is not { } stored)
            return null;
        return new DocumentTemplate(stored.Key, stored.Name, stored.Description, stored.Brief, string.Empty,
            ReadSections(stored.Sections), stored.Content);
    }

    /// <summary>A stored template's sections.</summary>
    public static IReadOnlyList<TemplateSection> ReadSections(string json) =>
        JsonSerializer.Deserialize<List<TemplateSection>>(json, TemplateCatalog.Json) ?? [];

    /// <summary>The content of a workspace template, with each section's node naming the section made from it.</summary>
    public static JsonElement ContentFor(DocumentTemplate template, IReadOnlyDictionary<string, Guid> sectionIds)
    {
        using var document = JsonDocument.Parse(template.Content!, ContentOptions);
        var map = template.Sections.ToDictionary(s => Guid.Parse(s.Ref), s => sectionIds[s.Ref]);
        var rewritten = DuplicateContent.Rewrite(document.RootElement, map, new Dictionary<Guid, Guid>());
        return JsonSerializer.SerializeToElement(rewritten, ContentWrite);
    }

    /// <summary>The template sections, and how many inputs were left out (sections of other documents).</summary>
    private async Task<(List<TemplateSection> Sections, int LeftOut)> SectionsAsync(
        IReadOnlyList<LiveSection> held, CancellationToken cancellationToken)
    {
        var heldIds = held.Select(s => s.Id).ToHashSet();
        var slots = new Dictionary<Guid, TemplateInput>();
        var leftOut = 0;
        var result = new List<TemplateSection>();
        foreach (var section in held)
        {
            var inputs = new List<TemplateInput>();
            foreach (var input in section.Inputs.Where(i => i.Enabled))
            {
                if (input.Kind == SectionInputKind.Section)
                {
                    if (input.UpstreamSectionId is { } upstream && heldIds.Contains(upstream))
                        inputs.Add(new TemplateInput(null, null, null, null, null, null, null, upstream.ToString("D")));
                    else
                        leftOut++;
                    continue;
                }
                if (input.SourceId is not { } sourceId)
                    continue;
                if (!slots.TryGetValue(sourceId, out var slot))
                {
                    if (await sources.GetByIdAsync(sourceId, cancellationToken) is not { } source)
                    {
                        leftOut++;
                        continue;
                    }
                    slot = SlotFor(source, $"source{slots.Count + 1}");
                    slots[sourceId] = slot;
                }
                inputs.Add(slot);
            }
            result.Add(new TemplateSection(
                section.Id.ToString("D"), section.Title, string.IsNullOrWhiteSpace(section.Instruction) ? null : section.Instruction,
                section.Mode, section.Changes,
                new TemplateRhythm(section.RhythmKind, section.RhythmTime?.ToString("HH:mm", CultureInfo.InvariantCulture), section.RhythmWeekday),
                section.AddPosition, inputs.Distinct().ToList()));
        }
        return (result, leftOut);
    }

    /// <summary>
    /// A slot for a source: its settings without anything secret as the defaults (C33's redaction), and the top-level
    /// text settings as the fields a form shows, filled in. Settings that are text rather than an object (a note's) are
    /// the default a new source takes, with no field. A source whose settings held a secret says so in its hint.
    /// </summary>
    internal static TemplateInput SlotFor(Source source, string slot)
    {
        var (config, hadSecret) = ConnectionConfigRedactor.Redact(source.ConnectionConfig);
        JsonElement? defaults = null;
        var fields = new List<string>();
        string? hint = null;
        if (!string.IsNullOrWhiteSpace(config))
        {
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(config);
            }
            catch (JsonException)
            {
                parsed = null;
            }
            if (parsed is JsonObject settings)
            {
                fields.AddRange(settings
                    .Where(p => p.Value is JsonValue value && value.TryGetValue<string>(out var text) && text.Length is > 0 and <= MaxFieldLength)
                    .Select(p => p.Key));
                if (settings.Count > 0)
                    defaults = JsonSerializer.SerializeToElement(settings);
            }
            else if (config.Length <= MaxTextLength)
            {
                // Settings that are text (a note's): a new source gets the same text.
                defaults = JsonSerializer.SerializeToElement(config);
                hint = $"A new source starts with {source.Name}'s text as it was when the template was saved; change it in the source's settings.";
            }
        }
        if (hadSecret)
            hint = $"{source.Name} has a token or headers that templates don't keep: choose it again, or add them to the new source's settings afterwards.";
        else if (ConnectionConfigRedactor.HiddenKeys(config).Count > 0)
            hint = $"{source.Name} has a key in its address that templates don't keep: choose it again, or enter the key instead of {ConnectionConfigRedactor.Hidden}.";
        return new TemplateInput(slot, source.Name, source.Name, source.ConnectorType, fields, defaults, source.CheckInterval, null,
            hint, null, source.Id);
    }
}

/// <summary>413 <c>template-too-large</c>: the document is too long to keep as a template.</summary>
public sealed class TemplateTooLargeException() : ProblemException(
    "template-too-large", 413, "Too large for a template",
    $"This document is too long to save as a template (over {WorkspaceTemplate.MaxContentBytes / (1024 * 1024)} MiB of content).");
