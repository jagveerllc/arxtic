using Arxtic.Application.Common;
using Arxtic.Domain.Sources;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// <c>POST …/sources/{id}/hook/rotate</c> (CONTRACTS C34.2): a new hook ID and secret, and the old ones stop at once. In
/// Linear mode the secret is Linear's, so only the hook ID changes (a new one is pasted with <c>PUT</c>).
/// </summary>
public sealed record RotateSourceHookCommand(Guid ProjectId, Guid SourceId, string RequesterSub) : IRequest<SourceHookDetails>;

public sealed class RotateSourceHookCommandValidator : AbstractValidator<RotateSourceHookCommand>
{
    public RotateSourceHookCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.SourceId).NotEmpty();
        RuleFor(x => x.RequesterSub).NotEmpty();
    }
}

public sealed class RotateSourceHookCommandHandler(
    SourceHookAccess access,
    ISourceHookStore hooks,
    AppSecret app,
    TimeProvider time,
    ILogger<RotateSourceHookCommandHandler> logger) : IRequestHandler<RotateSourceHookCommand, SourceHookDetails>
{
    public async Task<SourceHookDetails> Handle(RotateSourceHookCommand request, CancellationToken cancellationToken)
    {
        var (_, source) = await access.RequireAsync(request.RequesterSub, request.ProjectId, request.SourceId, cancellationToken);
        var hook = await hooks.GetBySourceAsync(source.Id, cancellationToken)
                   ?? throw new RuleException(404, "This source has no hook.");

        var secret = hook.Mode == HookMode.Linear ? null : HookSecrets.NewSecret();
        hook.Rotate(HookSecrets.NewHookId(), secret is null ? hook.SecretCiphertext : app.Seal(StoredSecrets.Hook, source.Id, secret),
            time.GetUtcNow().UtcDateTime);
        await hooks.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Hook of source {SourceId} rotated", source.Id);
        return new SourceHookDetails(hook, secret ?? app.Open(StoredSecrets.Hook, source.Id, hook.SecretCiphertext));
    }
}
