using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.LiveSections.Templates;

/// <summary>Where a template comes from: the built-in ones, or a workspace's own (C14.1).</summary>
public enum TemplateScope
{
    BuiltIn,
    Workspace
}

/// <summary>
/// A template as the gallery shows it (C12 <c>TemplateSummary</c>, C44): its sections, the inputs a create request
/// fills (each slot with the connector config <c>fields</c> a form asks for, and a hint), the connectors its slots
/// use (<c>requires</c>), whether this server has every one of them set up (<c>available</c>, from the connector
/// catalog), and the key of its <c>sample</c>, if it has one. A workspace's own template (C14.1) also has its
/// <c>id</c>, who made it and when, and whether the caller may rename or delete it (<c>canManage</c>: its maker, or an
/// Owner or Admin); the answer to saving one says how many section inputs it left out (<c>leftOut</c>, null elsewhere).
/// </summary>
public sealed record TemplateSummaryView(
    string Key, string Name, string Description, IReadOnlyList<TemplateSectionView> Sections, IReadOnlyList<TemplateSlotView> Inputs,
    IReadOnlyList<ConnectorType> Requires, bool Available, string? Sample = null, TemplateScope Scope = TemplateScope.BuiltIn, Guid? Id = null,
    UserRef? CreatedBy = null, DateTime? CreatedAt = null, bool CanManage = false, int? LeftOut = null);

public sealed record TemplateSectionView(string Ref, string Title, LiveSectionMode Mode);

/// <param name="SameAs">An earlier slot whose field values this one usually takes: a form offers to reuse them.</param>
/// <param name="Optional">Whether it can be left empty: the document then goes without what reads only this.</param>
/// <param name="Defaults">A workspace template's field values, from the source it was made from: a form starts with them.</param>
/// <param name="SourceId">The source a workspace template's slot was made from: a form offers it first when the project has it.</param>
public sealed record TemplateSlotView(
    string Slot, string Label, ConnectorType Connector, IReadOnlyList<string> Fields, string? Hint, string? SameAs, bool Optional = false,
    IReadOnlyDictionary<string, string>? Defaults = null, Guid? SourceId = null);

/// <summary>The built-in templates, then the workspace's own, newest first. Any member may list them.</summary>
public sealed record ListTemplatesQuery(string Sub, string WorkspaceSlug) : IRequest<IReadOnlyList<TemplateSummaryView>>;

public sealed class ListTemplatesQueryValidator : AbstractValidator<ListTemplatesQuery>
{
    public ListTemplatesQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
    }
}

public sealed class ListTemplatesQueryHandler(
    IUserRepository users, IAccessControlService access, TemplateCatalog catalog, IWorkspaceTemplateRepository workspaceTemplates,
    TemplateViews views) : IRequestHandler<ListTemplatesQuery, IReadOnlyList<TemplateSummaryView>>
{
    public async Task<IReadOnlyList<TemplateSummaryView>> Handle(ListTemplatesQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var own = await workspaceTemplates.ListAsync(caller.Workspace.Id, cancellationToken);
        return [.. catalog.All.Select(views.BuiltIn), .. await views.WorkspaceAsync(caller, own, cancellationToken)];
    }
}

/// <summary>Gallery views of templates (C12 <c>TemplateSummary</c>).</summary>
public sealed class TemplateViews(IUserRepository users, IConnectorFactory connectors, TemplateCatalog catalog)
{
    public TemplateSummaryView BuiltIn(DocumentTemplate template) =>
        View(template) with { Sample = catalog.Find(TemplateCatalog.SamplePrefix + template.Key)?.Key };

    public async Task<IReadOnlyList<TemplateSummaryView>> WorkspaceAsync(
        WorkspaceCaller caller, IReadOnlyList<WorkspaceTemplateSummary> templates, CancellationToken cancellationToken)
    {
        if (templates.Count == 0)
            return [];
        var people = (await users.GetByIdsAsync(templates.Select(t => t.CreatedByUserId).Distinct().ToList(), cancellationToken))
            .ToDictionary(u => u.Id, UserRef.From);
        return templates.Select(t =>
        {
            var template = new DocumentTemplate(WorkspaceTemplate.KeyOf(t.Id), t.Name, t.Description, null, string.Empty,
                WorkspaceTemplates.ReadSections(t.Sections));
            return View(template) with
            {
                Scope = TemplateScope.Workspace,
                Id = t.Id,
                CreatedBy = people.GetValueOrDefault(t.CreatedByUserId) ?? UserRef.Unknown(t.CreatedByUserId),
                CreatedAt = t.CreatedAt,
                CanManage = CanManage(caller, t.CreatedByUserId)
            };
        }).ToList();
    }

    /// <summary>Its maker while they can edit content, or an Owner or Admin.</summary>
    public static bool CanManage(WorkspaceCaller caller, Guid createdBy) =>
        caller.Role is WorkspaceRole.Owner or WorkspaceRole.Admin
        || (caller.Role.Allows(WorkspacePermission.EditContent) && createdBy == caller.User.Id);

    private TemplateSummaryView View(DocumentTemplate template)
    {
        var available = ConnectorCatalog.Available(connectors).ToHashSet();
        var requires = template.Slots.Select(s => s.Connector!.Value).Distinct().ToList();
        return new TemplateSummaryView(
            template.Key, template.Name, template.Description,
            template.Sections.Select(s => new TemplateSectionView(s.Ref, s.Title, s.Mode)).ToList(),
            template.Slots.Select(s => new TemplateSlotView(s.Slot!, s.Label!, s.Connector!.Value, s.Fields ?? [], s.Hint, s.SameAs, s.Optional,
                s.SourceId is null ? null : Defaults(s), s.SourceId)).ToList(),
            requires, requires.All(available.Contains));
    }

    /// <summary>A slot's field values from its config defaults (text settings only).</summary>
    private static IReadOnlyDictionary<string, string> Defaults(TemplateInput slot)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (slot.Config is { ValueKind: JsonValueKind.Object } config)
        {
            foreach (var field in slot.Fields ?? [])
            {
                if (config.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String)
                    values[field] = value.GetString()!;
            }
        }
        return values;
    }
}
