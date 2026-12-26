using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.LiveSections.Commands;

/// <summary>
/// "Keep as it is" on a stale section (Members and above): its inputs changed, someone looked, and the text stays. It
/// shows Kept as written until they change again. A section that isn't stale is returned as it is.
/// </summary>
public sealed record KeepSectionCommand(string Sub, string WorkspaceSlug, Guid SectionId) : IRequest<LiveSectionView>;

public sealed class KeepSectionCommandValidator : AbstractValidator<KeepSectionCommand>
{
    public KeepSectionCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
    }
}

public sealed class KeepSectionCommandHandler(
    IDocumentAccessResolver documentAccess,
    ILiveSectionRepository sections,
    SectionNotifier notifier,
    LiveSectionViewBuilder views,
    TimeProvider time,
    ILogger<KeepSectionCommandHandler> logger) : IRequestHandler<KeepSectionCommand, LiveSectionView>
{
    public async Task<LiveSectionView> Handle(KeepSectionCommand request, CancellationToken cancellationToken)
    {
        var (_, section, document) = await LiveSectionAccess.RequireAsync(
            documentAccess, sections, request.Sub, request.WorkspaceSlug, request.SectionId, WorkspacePermission.EditContent, cancellationToken);
        LiveSectionAccess.RequireEditable(document);
        section = await SectionWrites.SaveLatestAsync(sections, section.Id, latest =>
        {
            if (latest.StaleReason is not null)
                latest.KeepAsWritten(time.GetUtcNow().UtcDateTime);
            return Task.CompletedTask;
        }, logger, cancellationToken);
        await notifier.SettleAsync(section, cancellationToken);
        return await views.ViewAsync(section, cancellationToken);
    }
}
