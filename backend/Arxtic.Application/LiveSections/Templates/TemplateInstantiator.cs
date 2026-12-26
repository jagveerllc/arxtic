using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Authorization;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Duplication;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Commands;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using FluentValidation;
using FluentValidation.Results;
using Jagveer.Platform.Runtime;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.LiveSections.Templates;

/// <summary>
/// Creates a document from a template (CONTRACTS C14). <c>inputs</c> fills each source slot with
/// <c>{"sourceId"}</c> (a source of the workspace) or <c>{"connector", "config"}</c> (a new source in the document's
/// project, created through the sources commands; the template's config defaults are merged in and its check interval
/// is raised to the floor in force). An optional slot the request leaves out goes, with the sections that read only it,
/// and one whose text the template brings along (a sample's note) needs no mention. Then the live markers get real
/// section ids, the collab service creates the document, the sections are created (within the <c>live_sections</c>
/// limit) and each section that reads a source is queued for its first fill, as is each section that reads only other
/// sections. Daily and weekly rhythms keep the reader's time (<c>timezone</c>, UTC by
/// default). Sections that only read other sections run when those change. If a later step fails, the new document
/// and sources are removed again. Before anything is made, each new source's connector must be set up on this server,
/// and one that reads through an account needs the project's connected account (C44); otherwise the request is 400.
/// A workspace's own template (C14.1, <c>workspace:&lt;id&gt;</c>, of the caller's workspace only) is created from its
/// stored content the same way, and the people its text mentions aren't told again.
/// </summary>
public sealed class TemplateInstantiator(
    TemplateCatalog catalog,
    WorkspaceTemplates workspaceTemplates,
    IDocumentMentionRepository mentions,
    IMediator mediator,
    DocumentCreator creator,
    IDocumentRepository documents,
    ISourceRepository sources,
    ILiveSectionRepository sections,
    SectionInputs sectionInputs,
    IOptions<SourcesOptions> sourceOptions,
    ICollabClient collab,
    IUpdateJobRepository jobs,
    IConnectorFactory connectors,
    IProjectAccountRepository accounts,
    InboundAddresses inboundAddresses,
    AppSecret app,
    TimeProvider time,
    ILogger<TemplateInstantiator> logger)
{
    /// <summary>The most a source's name may be (the sources command's cap).</summary>
    private const int MaxSourceNameLength = 200;

    /// <summary>The new document, and the sources made for its slots (an inbound email source with its address).</summary>
    /// <exception cref="ValidationException">An unknown template, a missing or malformed slot.</exception>
    public async Task<(Document Document, IReadOnlyList<TemplateSourceView> Sources)> CreateAsync(
        WorkspaceCaller caller, Project project, string title, string templateKey, JsonElement? inputs, string? timeZone,
        CancellationToken cancellationToken)
    {
        var template = catalog.Find(templateKey)
                       ?? await workspaceTemplates.FindAsync(caller.Workspace.Id, templateKey, cancellationToken)
                       ?? throw Invalid("Content.TemplateKey", $"There is no template '{templateKey}'.");
        var slots = ReadSlots(template, inputs);
        template = template.Without(template.Slots.Select(s => s.Slot!).Except(slots.Keys).ToList());
        await RequireConnectorsAsync(project, template, slots, cancellationToken);

        var workspaceEntitlements = caller.Workspace.PlanAt(time);
        workspaceEntitlements.RequireRoom(EntitlementKeys.Limits.LiveSections,
            await sections.CountInWorkspaceAsync(caller.Workspace.Id, cancellationToken) + template.Sections.Count - 1);

        var created = new List<Source>();
        Document? document = null;
        try
        {
            var seen = new Dictionary<string, Guid?>(StringComparer.Ordinal);
            var made = new Dictionary<string, Source>(StringComparer.Ordinal);
            var sourceIds = await ResolveSourcesAsync(caller, project, title, template, slots, created, made, seen, cancellationToken);
            var ids = template.Sections.ToDictionary(s => s.Ref, _ => Guid.NewGuid());
            var content = template.Content is null
                ? CollabContent.FromMarkdown(TemplateCatalog.Marker().Replace(template.Markdown, m => $"<!-- live:{ids[m.Groups[1].Value]} -->"))
                : CollabContent.FromJson(WorkspaceTemplates.ContentFor(template, ids));

            document = await creator.CreateAsync(caller, project, title, content, CollabCreateReason.Created, template.Key, cancellationToken);
            document.SetBrief(template.Brief);
            await documents.SaveChangesAsync(cancellationToken);

            var now = time.GetUtcNow().UtcDateTime;
            var list = template.Sections.Select(t =>
            {
                var section = new LiveSection(document.Id, caller.Workspace.Id, t.Title, t.Instruction, t.Mode, t.Changes, Rhythm(t.Rhythm, timeZone),
                    t.AddPosition ?? AddPosition.Top, caller.User.Id, now, placedAt: now, id: ids[t.Ref]);
                section.SetInputs(t.Inputs.Select(i => i.Section is { } other
                    ? new SectionInputSpec(SectionInputKind.Section, ids[other])
                    : new SectionInputSpec(SectionInputKind.Source, sourceIds[i.Slot!], SeenSnapshotId: seen.GetValueOrDefault(i.Slot!))).Distinct().ToList(), now);
                return section;
            }).ToList();

            await sections.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
            {
                workspaceEntitlements.RequireRoom(EntitlementKeys.Limits.LiveSections,
                    await sections.CountInWorkspaceAsync(caller.Workspace.Id, ct) + list.Count - 1);
                foreach (var section in list)
                    await sections.AddAsync(section, ct);
                await sections.SaveChangesAsync(ct);
            }, cancellationToken);

            // As a section created on its own: every section with inputs gets its first fill, one that reads only other
            // sections too (a Watch section records what it compares against; CONTRACTS C14).
            foreach (var section in list.Where(s => s.SourceIds().Any() || s.UpstreamSectionIds().Any()))
                await jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, section.Id, TriggerType.FirstFill, now, caller.User.Id), cancellationToken);

            if (template.Content is not null)
                await SettleMentionsAsync(document, content.Json!.Value);

            logger.LogInformation("Created document {DocumentId} from template {Template}: {Sections} live sections, {Sources} new sources",
                document.Id, template.Key, list.Count, created.Count);
            var inbound = made.Values.Any(s => s.ConnectorType == ConnectorType.InboundEmail)
                ? await inboundAddresses.DisplayAsync(made.Values.Select(s => s.Id).ToList(), cancellationToken)
                : new Dictionary<Guid, string>();
            return (document, made.Select(m => new TemplateSourceView(
                m.Key, m.Value.Id, m.Value.Name, m.Value.ConnectorType, inbound.GetValueOrDefault(m.Value.Id))).ToList());
        }
        catch
        {
            await CleanUpAsync(document, created);
            throw;
        }
    }

    /// <summary>The slots of the request, each checked: as a source id or a connector and config. Only optional ones may be missing.</summary>
    private static Dictionary<string, JsonElement> ReadSlots(DocumentTemplate template, JsonElement? inputs)
    {
        var given = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (inputs is { ValueKind: JsonValueKind.Object } provided)
        {
            foreach (var property in provided.EnumerateObject())
                given[property.Name] = property.Value;
        }
        else if (inputs is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
            throw Invalid("Content.Inputs", "inputs must be an object of slots.");

        foreach (var slot in template.Slots)
        {
            if (!given.TryGetValue(slot.Slot!, out var value))
            {
                if (slot.Optional)
                    continue;
                if (slot.Config is { ValueKind: JsonValueKind.String })
                    given[slot.Slot!] = value = JsonSerializer.SerializeToElement(new { });
            }
            if (value.ValueKind != JsonValueKind.Object)
                throw Invalid($"Content.Inputs.{slot.Slot}", $"The template needs {slot.Label}.");
        }
        var unknown = given.Keys.Except(template.Slots.Select(s => s.Slot!)).FirstOrDefault();
        if (unknown is not null)
            throw Invalid($"Content.Inputs.{unknown}", $"The template has no input '{unknown}'.");
        return given;
    }

    private async Task<Dictionary<string, Guid>> ResolveSourcesAsync(
        WorkspaceCaller caller, Project project, string title, DocumentTemplate template, Dictionary<string, JsonElement> slots,
        List<Source> created, Dictionary<string, Source> made, Dictionary<string, Guid?> seen, CancellationToken cancellationToken)
    {
        var floor = CheckIntervalFloor.For(sourceOptions.Value, caller.Workspace.PlanAt(time));
        List<Source>? existing = null;
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var slot in template.Slots)
        {
            var value = slots[slot.Slot!];
            if (value.TryGetProperty("sourceId", out var chosen))
            {
                if (chosen.ValueKind != JsonValueKind.String || !Guid.TryParse(chosen.GetString(), out var sourceId))
                    throw Invalid($"Content.Inputs.{slot.Slot}.sourceId", "sourceId must be a source id.");
                await UseAsync(slot.Slot!, sourceId);
                continue;
            }

            var connector = ConnectorOf(slot, value);
            var config = MergeConfig(slot, connector, value);
            existing ??= (await sources.ListByProjectAsync(project.Id, cancellationToken)).ToList();
            if (SameSource.Find(app, existing, connector, config) is { } same)
            {
                await UseAsync(slot.Slot!, same.Id);
                continue;
            }
            var interval = slot.CheckInterval is { } wanted ? floor.Apply(wanted) : (CheckInterval?)null;
            var name = UniqueName(slot.Name ?? slot.Label!, title, existing.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));
            var source = await mediator.Send(new CreateSourceCommand(
                project.Id, connector, name, config, caller.User.Sub, interval), cancellationToken);
            existing.Add(source);
            created.Add(source);
            made[slot.Slot!] = source;
            ids[slot.Slot!] = source.Id;
        }
        return ids;

        // Checks it is a source of the workspace; its sections start from its latest snapshot.
        async Task UseAsync(string slot, Guid sourceId)
        {
            var spec = (await sectionInputs.ResolveAsync(caller.Workspace.Id, documentId: null, [new SectionInputRequest(SectionInputKind.Source, sourceId, null, true)], cancellationToken))[0];
            ids[slot] = sourceId;
            seen[slot] = spec.SeenSnapshotId;
        }
    }

    /// <summary>
    /// Every slot that makes a new source: its connector is set up on this server (the catalog's <c>available</c>), and
    /// when it reads through an account, the project has that account connected and working (C44). A slot filled with
    /// an existing source is left as it is.
    /// </summary>
    private async Task RequireConnectorsAsync(
        Project project, DocumentTemplate template, Dictionary<string, JsonElement> slots, CancellationToken cancellationToken)
    {
        foreach (var slot in template.Slots)
        {
            var value = slots[slot.Slot!];
            if (value.TryGetProperty("sourceId", out _))
                continue;
            var connector = ConnectorOf(slot, value);
            if (!connectors.Supports(connector))
                continue; // The sources command says so.
            ConnectorDescriptor descriptor;
            try
            {
                descriptor = connectors.GetConnector(connector).Describe();
            }
            catch (NotSupportedException)
            {
                continue; // No catalog entry: nothing to check.
            }
            if (!descriptor.Available)
                throw Invalid($"Content.Inputs.{slot.Slot}", $"{descriptor.Label} sources aren't set up on this server.");
            if (descriptor.Credential == CredentialNeed.Required && ConnectorProviders.TryParse(descriptor.CredentialProvider, out var provider) &&
                await accounts.FindAsync(project.Id, provider, cancellationToken) is not { RefusedAt: null })
                throw Invalid($"Content.Inputs.{slot.Slot}",
                    $"{slot.Label} reads through the project's {ConnectorProviders.NameOf(provider)} account: connect {ConnectorProviders.NameOf(provider)} in its sources first.");
        }
    }

    /// <summary>The slot's connector, or the one the request names instead.</summary>
    private static ConnectorType ConnectorOf(TemplateInput slot, JsonElement value)
    {
        var connector = slot.Connector!.Value;
        if (value.TryGetProperty("connector", out var named) &&
            (named.ValueKind != JsonValueKind.String || !Enum.TryParse(named.GetString(), ignoreCase: false, out connector) || !Enum.IsDefined(connector)))
            throw Invalid($"Content.Inputs.{slot.Slot}.connector", "connector must be a connector type.");
        return connector;
    }

    /// <summary>
    /// The request's config over the template's defaults (when the connector is the template's). A workspace template's
    /// text default (a note's, C14.1) is the config unless the request gives settings of its own.
    /// </summary>
    private static string? MergeConfig(TemplateInput slot, ConnectorType connector, JsonElement value)
    {
        if (connector == slot.Connector && slot.Config is { ValueKind: JsonValueKind.String } text
            && (!value.TryGetProperty("config", out var given) || given is { ValueKind: JsonValueKind.Object } && !given.EnumerateObject().Any()))
            return text.GetString();
        var merged = connector == slot.Connector && slot.Config is { ValueKind: JsonValueKind.Object } defaults
            ? JsonNode.Parse(defaults.GetRawText())!.AsObject()
            : new JsonObject();
        if (value.TryGetProperty("config", out var config))
        {
            if (config.ValueKind != JsonValueKind.Object)
                throw Invalid($"Content.Inputs.{slot.Slot}.config", "config must be an object.");
            foreach (var property in config.EnumerateObject())
                merged[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }
        return merged.Count == 0 ? null : merged.ToJsonString();
    }

    /// <summary>
    /// The slot's name, or, when the project already has a source of that name (ignoring case), the name with the
    /// document's title ("Releases (Release notes)"), then numbered ("Releases (Release notes) 2").
    /// </summary>
    internal static string UniqueName(string name, string title, IReadOnlySet<string> taken)
    {
        if (!taken.Contains(name))
            return name;
        var cleanTitle = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var named = cleanTitle.Length == 0 ? name : Cut($"{name} ({cleanTitle})", MaxSourceNameLength);
        if (!taken.Contains(named))
            return named;
        for (var n = 2; ; n++)
        {
            var suffix = $" {n}";
            var numbered = Cut(named, MaxSourceNameLength - suffix.Length) + suffix;
            if (!taken.Contains(numbered))
                return numbered;
        }
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd();

    /// <summary>The template's rhythm in the reader's time zone (UTC when none was given).</summary>
    private static SectionRhythm Rhythm(TemplateRhythm rhythm, string? timeZone) => new(
        rhythm.Kind,
        rhythm.Time is { } time ? TimeOnly.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture) : null,
        rhythm.Weekday,
        string.IsNullOrWhiteSpace(timeZone) ? null : timeZone.Trim());

    /// <summary>
    /// Records the people a workspace template's text mentions as told, before the mention sweep reads the new document:
    /// a document made from a template isn't news to them. Best effort.
    /// </summary>
    private async Task SettleMentionsAsync(Document document, JsonElement content)
    {
        var people = DuplicateContent.Read(content).MentionedUserIds;
        if (people.Count == 0)
            return;
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            foreach (var userId in people)
            {
                await mentions.TryAddAsync(new DocumentMention(document.Id, userId, now), CancellationToken.None);
                await mentions.TryMarkNotifiedAsync(document.Id, userId, now, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't record the mentions of document {DocumentId} made from a template; the sweep may tell those people", document.Id);
        }
    }

    private async Task CleanUpAsync(Document? document, List<Source> created)
    {
        try
        {
            if (document is not null)
            {
                await sections.DeleteByDocumentAsync(document.Id, CancellationToken.None);
                await collab.TryDeleteDocumentAsync(document.Id, logger, CancellationToken.None);
                await documents.DeleteAsync(document, CancellationToken.None);
                await documents.SaveChangesAsync(CancellationToken.None);
            }
            foreach (var source in created)
                await sources.DeleteAsync(source, CancellationToken.None);
            if (created.Count > 0)
                await sources.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't remove what a failed template creation made (document {DocumentId}, {Sources} sources)",
                document?.Id, created.Count);
        }
    }

    private static ValidationException Invalid(string property, string message) => new([new ValidationFailure(property, message)]);
}

/// <summary>
/// A source a template made for one of its slots (CONTRACTS C14), in the create response's <c>createdSources</c>. An
/// inbound email source carries its address, so the person can start forwarding mail at once.
/// </summary>
public sealed record TemplateSourceView(string Slot, Guid SourceId, string Name, ConnectorType ConnectorType, string? InboundAddress);
