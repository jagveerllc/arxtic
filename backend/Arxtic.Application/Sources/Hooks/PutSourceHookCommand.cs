using Arxtic.Application.Common;
using Arxtic.Application.Connectors;
using Arxtic.Domain.Sources;
using FluentValidation;
using FluentValidation.Results;
using Jagveer.Platform.Runtime;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// <c>PUT …/sources/{id}/hook {mode, enabled, providerSecret?}</c> (CONTRACTS C34.2). A new hook gets a new hook ID
/// and secret (<see cref="PutSourceHookResult.Created"/>); an existing one keeps them, unless the mode moves to or
/// from Linear, whose secret is Linear's own (<paramref name="ProviderSecret"/>, required there and nowhere else).
/// </summary>
public sealed record PutSourceHookCommand(
    Guid ProjectId, Guid SourceId, HookMode Mode, bool Enabled, string? ProviderSecret, string RequesterSub)
    : IRequest<PutSourceHookResult>;

public sealed record PutSourceHookResult(SourceHookDetails Details, bool Created);

public sealed class PutSourceHookCommandValidator : AbstractValidator<PutSourceHookCommand>
{
    public PutSourceHookCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.SourceId).NotEmpty();
        RuleFor(x => x.RequesterSub).NotEmpty();
        RuleFor(x => x.Mode).IsInEnum();
        RuleFor(x => x.ProviderSecret)
            .Null().When(x => x.Mode != HookMode.Linear)
            .WithMessage("providerSecret is only for Linear mode.");
        RuleFor(x => x.ProviderSecret)
            .Must(s => s is null || (s.Trim().Length > 0 && s.Trim().Length <= HookSecrets.MaxProviderSecretLength && !s.Any(char.IsControl)))
            .WithMessage($"providerSecret must be 1 to {HookSecrets.MaxProviderSecretLength} characters on one line.");
    }
}

public sealed class PutSourceHookCommandHandler(
    SourceHookAccess access,
    ISourceHookStore hooks,
    AppSecret app,
    IConnectorFactory connectors,
    HookVerifiers verifiers,
    TimeProvider time,
    ILogger<PutSourceHookCommandHandler> logger) : IRequestHandler<PutSourceHookCommand, PutSourceHookResult>
{
    public async Task<PutSourceHookResult> Handle(PutSourceHookCommand request, CancellationToken cancellationToken)
    {
        var (user, source) = await access.RequireAsync(request.RequesterSub, request.ProjectId, request.SourceId, cancellationToken);
        if (!HookModePolicy.Allows(connectors, source.ConnectorType, request.Mode, verifiers))
            throw new HookModeNotAllowedException(request.Mode, source.ConnectorType);

        var existing = await hooks.GetBySourceAsync(source.Id, cancellationToken);
        var providerSecret = request.ProviderSecret?.Trim();
        var linear = request.Mode == HookMode.Linear;
        var secretChanges = existing is null || (existing.Mode == HookMode.Linear) != linear || providerSecret is not null;
        if (linear && secretChanges && providerSecret is null)
            throw new ValidationException([new ValidationFailure(nameof(request.ProviderSecret), "Linear mode needs Linear's signing secret.")]);

        var secret = secretChanges ? (linear ? providerSecret! : HookSecrets.NewSecret()) : null;
        var ciphertext = secret is null ? null : app.Seal(StoredSecrets.Hook, source.Id, secret);
        var hook = existing;
        if (hook is null)
        {
            hook = new SourceHook(source.Id, HookSecrets.NewHookId(), request.Mode, ciphertext!, request.Enabled, user.Id,
                time.GetUtcNow().UtcDateTime);
            await hooks.AddAsync(hook, cancellationToken);
        }
        else
        {
            hook.Configure(request.Mode, request.Enabled, ciphertext);
        }
        await hooks.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Hook of source {SourceId} {Action}: {Mode}, {State}", source.Id,
            existing is null ? "created" : "updated", hook.Mode, hook.Enabled ? "on" : "off");
        return new PutSourceHookResult(
            new SourceHookDetails(hook, secret ?? app.Open(StoredSecrets.Hook, source.Id, hook.SecretCiphertext)),
            Created: existing is null);
    }
}
