using Arxtic.Application.Common;
using Arxtic.Domain.Sources;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime;
using MediatR;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>A source's hook with its secret in clear (null when it no longer decrypts), for the member routes.</summary>
public sealed record SourceHookDetails(SourceHook Hook, string? Secret);

/// <summary><c>GET …/sources/{id}/hook</c> (CONTRACTS C34.2): Edit only, since it shows the secret. 404 when there's none.</summary>
public sealed record GetSourceHookQuery(Guid ProjectId, Guid SourceId, string RequesterSub) : IRequest<SourceHookDetails>;

public sealed class GetSourceHookQueryValidator : AbstractValidator<GetSourceHookQuery>
{
    public GetSourceHookQueryValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.SourceId).NotEmpty();
        RuleFor(x => x.RequesterSub).NotEmpty();
    }
}

public sealed class GetSourceHookQueryHandler(SourceHookAccess access, ISourceHookStore hooks, AppSecret app)
    : IRequestHandler<GetSourceHookQuery, SourceHookDetails>
{
    public async Task<SourceHookDetails> Handle(GetSourceHookQuery request, CancellationToken cancellationToken)
    {
        var (_, source) = await access.RequireAsync(request.RequesterSub, request.ProjectId, request.SourceId, cancellationToken);
        var hook = await hooks.GetBySourceAsync(source.Id, cancellationToken)
                   ?? throw new RuleException(404, "This source has no hook.");
        return new SourceHookDetails(hook, app.Open(StoredSecrets.Hook, source.Id, hook.SecretCiphertext));
    }
}
