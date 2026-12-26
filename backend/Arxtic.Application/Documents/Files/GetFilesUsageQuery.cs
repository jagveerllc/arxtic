using Arxtic.Application.Authorization;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Runtime.Downloads;
using MediatR;

namespace Arxtic.Application.Documents.Files;

/// <summary>
/// What the workspace's files take of its plan (CONTRACTS C22 <c>GET /api/workspaces/{slug}/files/usage</c>), for any
/// member: next to the plan's <c>storage_mb</c> and <c>monthly_delivery_mb</c>.
/// </summary>
public sealed record GetFilesUsageQuery(string Sub, string WorkspaceSlug) : IRequest<FilesUsage>;

public sealed class GetFilesUsageQueryValidator : AbstractValidator<GetFilesUsageQuery>
{
    public GetFilesUsageQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
    }
}

public sealed class GetFilesUsageQueryHandler(
    IUserRepository users, IAccessControlService access, IDocumentFileRepository files, DownloadMeter downloads)
    : IRequestHandler<GetFilesUsageQuery, FilesUsage>
{
    public async Task<FilesUsage> Handle(GetFilesUsageQuery request, CancellationToken cancellationToken)
    {
        var (_, workspace, _) = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        return await downloads.UsageAsync(
            workspace.ExternalId, await files.TotalBytesAsync(workspace.Id, cancellationToken), cancellationToken);
    }
}
