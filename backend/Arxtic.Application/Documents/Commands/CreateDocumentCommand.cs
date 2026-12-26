using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections.Templates;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Commands;

/// <summary>
/// Initial content of a new document: Markdown, or a template with its inputs. Neither gives an empty document.
/// </summary>
/// <param name="Timezone">For a template: the IANA time zone its sections' daily and weekly rhythms use (UTC when omitted).</param>
public sealed record CreateDocumentContent(string? Markdown, string? TemplateKey, JsonElement? Inputs, string? Timezone = null);

/// <summary>
/// Creates a document in a project of the workspace (any role that may edit content), through
/// <see cref="DocumentCreator"/>, or from a built-in template with its live sections (<see cref="TemplateInstantiator"/>).
/// </summary>
public sealed record CreateDocumentCommand(
    string Sub,
    string WorkspaceSlug,
    Guid ProjectId,
    string Title,
    CreateDocumentContent? Content) : IRequest<DocumentView>;

public sealed class CreateDocumentCommandValidator : AbstractValidator<CreateDocumentCommand>
{
    /// <summary>About 500 pages: well past a typical document, well short of the request size limit.</summary>
    public const int MaxMarkdownLength = 1_000_000;

    public CreateDocumentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.ProjectId).NotEmpty().WithMessage("Project id is required");
        RuleFor(x => x.Title).NotEmpty().WithMessage("Title is required")
            .Must(t => t.Trim().Length <= Document.MaxTitleLength)
            .WithMessage($"Title must be {Document.MaxTitleLength} characters or less");
        When(x => x.Content is not null, () =>
        {
            RuleFor(x => x.Content!.Markdown).MaximumLength(MaxMarkdownLength)
                .WithMessage($"Markdown must be {MaxMarkdownLength} characters or less");
            RuleFor(x => x.Content!.TemplateKey).MaximumLength(Document.MaxTemplateKeyLength);
            RuleFor(x => x.Content!.Markdown).Null().When(x => x.Content!.TemplateKey is not null)
                .WithMessage("Give Markdown or a template, not both.");
            RuleFor(x => x.Content!.Timezone)
                .Must(zone => zone is null || Arxtic.Domain.LiveSections.SectionRhythm.IsKnownTimeZone(zone))
                .WithMessage("timezone must be an IANA time zone, such as Europe/Berlin.");
        });
    }
}

public sealed class CreateDocumentCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    DocumentCreator creator,
    TemplateInstantiator templates,
    DocumentViewBuilder views) : IRequestHandler<CreateDocumentCommand, DocumentView>
{
    public async Task<DocumentView> Handle(CreateDocumentCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.EditContent, cancellationToken);
        var project = await creator.RequireProjectAsync(caller, request.ProjectId, cancellationToken);

        if (request.Content?.TemplateKey is { } templateKey)
        {
            var (fromTemplate, sources) = await templates.CreateAsync(
                caller, project, request.Title, templateKey, request.Content.Inputs, request.Content.Timezone, cancellationToken);
            var view = await views.ViewAsync(fromTemplate, DocumentAccess.EditorLevel(fromTemplate), cancellationToken);
            return view with { CreatedSources = sources };
        }

        var content = request.Content?.Markdown is { } markdown ? CollabContent.FromMarkdown(markdown) : null;
        var document = await creator.CreateAsync(caller, project, request.Title, content, CollabCreateReason.Created, cancellationToken);
        return await views.ViewAsync(document, DocumentAccess.EditorLevel(document), cancellationToken);
    }
}
