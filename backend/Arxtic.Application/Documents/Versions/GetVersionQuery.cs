using Jagveer.Platform.Contracts.Problems;
using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Versions;

/// <summary>
/// One version of a document with its content; a version of another document is not found. Viewers get its accepted
/// view (<see cref="AcceptedContent"/>): they never see pending suggestions, so they don't receive them here either.
/// </summary>
public sealed record GetVersionQuery(string Sub, string WorkspaceSlug, Guid DocumentId, Guid VersionId) : IRequest<VersionContentView>;

public sealed class GetVersionQueryValidator : AbstractValidator<GetVersionQuery>
{
    public GetVersionQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.VersionId).NotEmpty();
    }
}

public sealed class GetVersionQueryHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentVersionRepository versions,
    VersionViewBuilder views) : IRequestHandler<GetVersionQuery, VersionContentView>
{
    public async Task<VersionContentView> Handle(GetVersionQuery request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.Read, cancellationToken);

        var version = await versions.GetContentAsync(document.Id, request.VersionId, cancellationToken)
                      ?? throw new RuleException(404, "Version not found.");
        // A document nests up to doc-core's 64 levels, two JSON levels each.
        using var content = JsonDocument.Parse(version.ContentJson, new JsonDocumentOptions { MaxDepth = 512 });
        var shown = caller.RestoredLevel == DocumentAccessLevel.Edit ? content.RootElement.Clone() : AcceptedContent.Of(content.RootElement);
        return new VersionContentView(await views.ViewAsync(version.Version, cancellationToken), shown, version.Markdown);
    }
}
