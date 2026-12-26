using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents;
using Arxtic.Application.Google;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.OutsideAccounts;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Sources.Credentials;

/// <summary>
/// A project's connected account as members see it (CONTRACTS C33.4). It never holds a token.
/// </summary>
/// <param name="Id">What disconnects it: a project can have several Google accounts.</param>
/// <param name="Provider">The provider slug (<c>google</c>).</param>
/// <param name="Account">What tells the account apart: a team, a Jira site's host, a GitHub login; null when nothing does.</param>
/// <param name="ConnectedAt">When it was connected, or last connected again.</param>
/// <param name="CanDisconnect">The caller connected it, or is an Owner or Admin.</param>
/// <param name="Files">Google: the files picked with this account, the newest first, for someone who may edit the project.</param>
public sealed record CredentialView(
    Guid Id,
    string Provider,
    CredentialKind Kind,
    string Label,
    string? Account,
    CredentialStatus Status,
    UserRef ConnectedBy,
    DateTimeOffset ConnectedAt,
    bool CanDisconnect,
    IReadOnlyList<PickedFile>? Files = null)
{
    /// <summary>The settings a provider may use for <see cref="Account"/>, first match wins.</summary>
    private static readonly string[] AccountKeys = ["accountLogin", "teamDomain", "site", "workspaceName", "organization"];

    public static CredentialView From(OutsideAccount account, User? connectedBy, bool canDisconnect, DateTimeOffset now) =>
        new(
            account.Id,
            account.Provider,
            account.Kind(),
            account.Name,
            AccountOf(account.Settings()),
            account.Works(now) ? CredentialStatus.Active : CredentialStatus.NeedsReconnect,
            connectedBy is null ? UserRef.Unknown(account.ConnectedBy) : UserRef.From(connectedBy),
            account.ConnectedAt,
            canDisconnect);

    private static string? AccountOf(JsonElement settings)
    {
        foreach (var key in AccountKeys)
        {
            if (settings.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
                return key == "site" && Uri.TryCreate(text, UriKind.Absolute, out var site) ? site.Host : text;
        }
        return null;
    }
}

/// <summary>Who may disconnect an account (C33.4): the person who connected it, an Owner or an Admin.</summary>
internal static class CredentialPermissions
{
    public static bool CanDisconnect(OutsideAccount account, User user, WorkspaceRole role) =>
        role is WorkspaceRole.Owner or WorkspaceRole.Admin
        || (account.ConnectedBy == user.Id && WorkspacePermissions.CanEditContent(role));
}

/// <summary><c>GET …/projects/{projectId}/credentials</c>: the project's connected accounts, for any member.</summary>
public sealed record ListProjectCredentialsQuery(Guid ProjectId, string RequesterSub) : IRequest<IReadOnlyList<CredentialView>>;

public sealed class ListProjectCredentialsQueryHandler(
    IProjectAccountRepository projects, IUserRepository users, IAccessControlService access, TimeProvider time)
    : IRequestHandler<ListProjectCredentialsQuery, IReadOnlyList<CredentialView>>
{
    public async Task<IReadOnlyList<CredentialView>> Handle(ListProjectCredentialsQuery request, CancellationToken cancellationToken)
    {
        var (user, membership) = await ProjectAccess.RequireMembershipAsync(
            users, access, request.RequesterSub, request.ProjectId, WorkspacePermission.Read, cancellationToken);
        var accounts = await projects.ListAsync(request.ProjectId, cancellationToken);
        var people = (await users.GetByIdsAsync(accounts.Select(a => a.ConnectedBy).Distinct(), cancellationToken)).ToDictionary(u => u.Id);
        return accounts
            .Select(a => CredentialView.From(a, people.GetValueOrDefault(a.ConnectedBy),
                CredentialPermissions.CanDisconnect(a, user, membership.Role), time.GetUtcNow()) with
            {
                Files = a.Provider == ConnectorProviders.SlugOf(ConnectorType.GoogleDrive) && WorkspacePermissions.CanEditContent(membership.Role)
                    ? PickedFiles.Of(a) : null
            })
            .ToList();
    }
}

/// <summary>
/// <c>PUT …/projects/{projectId}/credentials/{provider} {token, metadata?}</c> (C33.4): connects a pasted token, after
/// one provider call checks it (422 <c>credential-rejected</c>). Token kinds only: a provider without an
/// <see cref="ITokenCredentialChecker"/> is 422 <c>credential-kind-not-allowed</c>.
/// </summary>
public sealed record PutTokenCredentialCommand(Guid ProjectId, string Provider, string Token, JsonElement? Metadata, string RequesterSub)
    : IRequest<PutTokenCredentialResult>;

public sealed record PutTokenCredentialResult(CredentialView Credential, bool Created);

public sealed class PutTokenCredentialCommandValidator : AbstractValidator<PutTokenCredentialCommand>
{
    public const int MaxTokenChars = 4096;
    public const int MaxMetadataChars = 4096;

    public PutTokenCredentialCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.Token).NotEmpty().MaximumLength(MaxTokenChars)
            .Must(token => token is null || !token.Trim().Any(char.IsWhiteSpace) && !token.Any(char.IsControl))
            .WithMessage("A token is one line without spaces.");
        RuleFor(x => x.Metadata)
            .Must(m => m is null || m.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined)
            .WithMessage("metadata is a JSON object.")
            .Must(m => m is null || m.Value.ValueKind != JsonValueKind.Object || m.Value.GetRawText().Length <= MaxMetadataChars)
            .WithMessage($"metadata is at most {MaxMetadataChars} characters.");
    }
}

public sealed class PutTokenCredentialCommandHandler(
    IProjectAccountRepository projects,
    ProjectAccounts accounts,
    IEnumerable<ITokenCredentialChecker> checkers,
    IUserRepository users,
    IAccessControlService access,
    TimeProvider time) : IRequestHandler<PutTokenCredentialCommand, PutTokenCredentialResult>
{
    public async Task<PutTokenCredentialResult> Handle(PutTokenCredentialCommand request, CancellationToken cancellationToken)
    {
        var (user, membership) = await ProjectAccess.RequireMembershipAsync(
            users, access, request.RequesterSub, request.ProjectId, WorkspacePermission.EditContent, cancellationToken);
        if (!ConnectorProviders.TryParse(request.Provider, out var provider))
            throw new RuleException(404, "No such provider.");
        var checker = checkers.FirstOrDefault(c => c.Provider == provider)
                      ?? throw new CredentialKindNotAllowedException(provider, CredentialKind.Token);

        var metadata = request.Metadata is { ValueKind: JsonValueKind.Object } given ? given : JsonSerializer.SerializeToElement(new { });
        var token = request.Token.Trim();
        var created = await projects.FindAsync(request.ProjectId, provider, cancellationToken) is null;
        OutsideProfile profile;
        try
        {
            // One provider call; CredentialRejectedException (422) goes to the caller.
            profile = await checker.CheckAsync(token, metadata, cancellationToken);
        }
        catch (CredentialRejectedException rejected) when (created)
        {
            // Nothing to reconnect yet: a first connect says so in its own words.
            throw new CredentialRejectedException(rejected.Provider, rejected.Reason, connecting: true);
        }

        var account = await accounts.ConnectAsync(membership, user, provider, profile, cancellationToken, key: token);
        return new PutTokenCredentialResult(CredentialView.From(account, user, canDisconnect: true, time.GetUtcNow()), created);
    }
}

/// <summary>
/// <c>DELETE …/projects/{projectId}/credentials/{id}</c> (C33.4, C33.6): by the person who connected it, an
/// Owner or an Admin (403 for anyone else). What a sign-in gave goes back to the service, unless another project uses the
/// same account. A GitHub App connection is only deleted: uninstalling happens on GitHub.
/// </summary>
public sealed record DisconnectCredentialCommand(Guid ProjectId, Guid AccountId, string RequesterSub) : IRequest;

public sealed class DisconnectCredentialCommandHandler(
    IProjectAccountRepository projects,
    IOutsideAccounts accounts,
    IUserRepository users,
    IAccessControlService access,
    IWorkspaceActivityLog activity,
    ILogger<DisconnectCredentialCommandHandler> logger) : IRequestHandler<DisconnectCredentialCommand>
{
    public async Task Handle(DisconnectCredentialCommand request, CancellationToken cancellationToken)
    {
        var (user, membership) = await ProjectAccess.RequireMembershipAsync(
            users, access, request.RequesterSub, request.ProjectId, WorkspacePermission.EditContent, cancellationToken);
        var account = (await projects.ListAsync(request.ProjectId, cancellationToken)).FirstOrDefault(a => a.Id == request.AccountId)
                      ?? throw new RuleException(404, "This project has no such connected account.");
        if (!CredentialPermissions.CanDisconnect(account, user, membership.Role))
            throw new RuleException(403, "Only the person who connected an account, an Owner or an Admin can disconnect it.");

        await accounts.RemoveAsync(account.Id, cancellationToken);
        logger.LogInformation("{Provider} disconnected from project {ProjectId} by {UserId}", account.Provider, request.ProjectId, user.Id);
        await activity.RecordAsync(new ActivityEntry(membership.Workspace.Id, WorkspaceActions.AccountDisconnected, user.Id)
        {
            PersonUserId = account.ConnectedBy == user.Id ? null : account.ConnectedBy,
            Target = ActivityTarget.Of(membership.Project),
            Subject = account.Provider,
            From = account.Name
        }, cancellationToken);
    }
}
