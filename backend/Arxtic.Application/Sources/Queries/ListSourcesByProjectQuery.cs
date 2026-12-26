using Arxtic.Application.Authorization;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Sources.Queries;

public sealed record ListSourcesByProjectQuery(Guid ProjectId, string RequesterSub) : IRequest<IReadOnlyList<Source>>;

public sealed class ListSourcesByProjectQueryHandler(
    ISourceRepository sourceRepository,
    IUserRepository userRepository,
    IAccessControlService accessControlService,
    ILogger<ListSourcesByProjectQueryHandler> logger) : IRequestHandler<ListSourcesByProjectQuery, IReadOnlyList<Source>>
{
    public async Task<IReadOnlyList<Source>> Handle(ListSourcesByProjectQuery request, CancellationToken cancellationToken)
    {
        await ProjectAccess.RequireAsync(
            userRepository, accessControlService, request.RequesterSub, request.ProjectId, cancellationToken);

        logger.LogDebug("Listing sources for project {ProjectId}", request.ProjectId);
        return await sourceRepository.ListByProjectAsync(request.ProjectId, cancellationToken);
    }
}
