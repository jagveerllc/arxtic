using Arxtic.Application.Authorization;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Archives;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Archives;

/// <summary>
/// An archive as its requester sees it (C48.5): its kind, scope and status, the job to follow, its progress and report,
/// and while an export's zip is ready a signed <see cref="DownloadUrl"/> valid ten minutes.
/// </summary>
public sealed record ArchiveView(
    Guid Id,
    ArchiveKind Kind,
    ArchiveScope Scope,
    ArchiveStatus Status,
    Guid? ProjectId,
    string FileName,
    long SizeBytes,
    Guid? JobId,
    int ItemsDone,
    int ItemsTotal,
    ArchiveReport? Report,
    string? Error,
    DateTime CreatedAt,
    DateTime? CompletedAt,
    DateTime ExpiresAt,
    string? DownloadUrl)
{
    public static ArchiveView Of(Archive archive, SignedArchiveUrls urls) => new(
        archive.Id, archive.Kind, archive.Scope, archive.Status, archive.ProjectId, archive.FileName, archive.SizeBytes, archive.JobId,
        archive.ItemsDone, archive.ItemsTotal, archive.Report, archive.Error, archive.CreatedAt, archive.CompletedAt, archive.ExpiresAt,
        archive is { Kind: ArchiveKind.Export, Status: ArchiveStatus.Succeeded, Storage: not null } ? urls.For(archive.Id) : null);
}

/// <summary>Starting archives: the checks every one shares, and queuing its job (C48.5).</summary>
public sealed class ArchiveRequests(
    IArchiveRepository archives,
    IUpdateJobRepository jobs,
    IOptions<ArchivesOptions> options,
    TimeProvider time)
{
    /// <summary>The most exports and imports one workspace has queued or running at once.</summary>
    public const int MaxActivePerWorkspace = 2;

    public async Task RequireRoomAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        if (await archives.CountActiveAsync(workspaceId, cancellationToken) >= MaxActivePerWorkspace)
            throw new ArchiveBusyException(MaxActivePerWorkspace);
    }

    public DateTime Now => time.GetUtcNow().UtcDateTime;

    public DateTime ExpiresAt => Now.AddHours(options.Value.RetentionHours);

    /// <summary>Saves the archive, queues its job in the archive lane, and records the job on it.</summary>
    public async Task QueueAsync(Archive archive, JobKind kind, Guid userId, CancellationToken cancellationToken)
    {
        await archives.AddAsync(archive, cancellationToken);
        await archives.SaveChangesAsync(cancellationToken);
        await EnqueueAsync(archive, kind, userId, cancellationToken);
    }

    /// <summary>Queues the job of an archive already saved, and records the job on it.</summary>
    public async Task EnqueueAsync(Archive archive, JobKind kind, Guid userId, CancellationToken cancellationToken)
    {
        var job = await jobs.EnqueueAsync(new UpdateJob(kind, archive.Id, TriggerType.Manual, Now, userId), cancellationToken);
        archive.AttachJob(job.Id);
        await archives.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>Exports a project as a zip (C48.1): any member who can read it. Answers 201 with the archive; the job does the work.</summary>
public sealed record ExportProjectArchiveCommand(string Sub, string WorkspaceSlug, Guid ProjectId) : IRequest<ArchiveView>;

public sealed class ExportProjectArchiveCommandValidator : AbstractValidator<ExportProjectArchiveCommand>
{
    public ExportProjectArchiveCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.ProjectId).NotEmpty();
    }
}

public sealed class ExportProjectArchiveCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IProjectRepository projects,
    ArchiveRequests requests,
    SignedArchiveUrls urls,
    IWorkspaceActivityLog activity,
    ILogger<ExportProjectArchiveCommandHandler> logger) : IRequestHandler<ExportProjectArchiveCommand, ArchiveView>
{
    public async Task<ArchiveView> Handle(ExportProjectArchiveCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var project = await projects.GetByIdAsync(request.ProjectId, cancellationToken);
        if (project is null || project.WorkspaceId != caller.Workspace.Id)
            throw new RuleException(404, "Project not found.");
        await requests.RequireRoomAsync(caller.Workspace.Id, cancellationToken);
        var archive = Archive.ForExport(caller.Workspace.Id, project.Id, caller.User.Id,
            ArchiveExporter.FileNameFor(caller.Workspace, project, requests.Now), requests.Now, requests.ExpiresAt);
        await requests.QueueAsync(archive, JobKind.ExportArchive, caller.User.Id, cancellationToken);
        logger.LogInformation("Queued export {ArchiveId} of project {ProjectId}", archive.Id, project.Id);
        await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.ExportRequested, caller.User.Id)
        {
            Target = ActivityTarget.Of(project)
        }, cancellationToken);
        return ArchiveView.Of(archive, urls);
    }
}

/// <summary>Exports every project of a workspace as a zip (C48.1): Owners and Admins.</summary>
public sealed record ExportWorkspaceArchiveCommand(string Sub, string WorkspaceSlug) : IRequest<ArchiveView>;

public sealed class ExportWorkspaceArchiveCommandValidator : AbstractValidator<ExportWorkspaceArchiveCommand>
{
    public ExportWorkspaceArchiveCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
    }
}

public sealed class ExportWorkspaceArchiveCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    ArchiveRequests requests,
    SignedArchiveUrls urls,
    IWorkspaceActivityLog activity,
    ILogger<ExportWorkspaceArchiveCommandHandler> logger) : IRequestHandler<ExportWorkspaceArchiveCommand, ArchiveView>
{
    public async Task<ArchiveView> Handle(ExportWorkspaceArchiveCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.ManageSettings, cancellationToken);
        await requests.RequireRoomAsync(caller.Workspace.Id, cancellationToken);
        var archive = Archive.ForExport(caller.Workspace.Id, null, caller.User.Id,
            ArchiveExporter.FileNameFor(caller.Workspace, null, requests.Now), requests.Now, requests.ExpiresAt);
        await requests.QueueAsync(archive, JobKind.ExportArchive, caller.User.Id, cancellationToken);
        logger.LogInformation("Queued export {ArchiveId} of workspace {WorkspaceId}", archive.Id, caller.Workspace.Id);
        await activity.RecordAsync(
            new ActivityEntry(caller.Workspace.Id, WorkspaceActions.ExportRequested, caller.User.Id), cancellationToken);
        return ArchiveView.Of(archive, urls);
    }
}

/// <summary>
/// Imports an uploaded zip into a project (C48.2): Members and above. The zip's directory is checked now, so a
/// refused archive answers 422 <c>invalid-archive</c> at once; the job does the rest.
/// </summary>
public sealed record ImportArchiveCommand(string Sub, string WorkspaceSlug, Guid ProjectId, string FileName, Stream Content) : IRequest<ArchiveView>;

public sealed class ImportArchiveCommandValidator : AbstractValidator<ImportArchiveCommand>
{
    public ImportArchiveCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.ProjectId).NotEmpty();
    }
}

public sealed class ImportArchiveCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IProjectRepository projects,
    ArchiveRequests requests,
    ArchiveStore store,
    IArchiveRepository archives,
    SignedArchiveUrls urls,
    ILogger<ImportArchiveCommandHandler> logger) : IRequestHandler<ImportArchiveCommand, ArchiveView>
{
    public async Task<ArchiveView> Handle(ImportArchiveCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.EditContent, cancellationToken);
        var project = await projects.GetByIdAsync(request.ProjectId, cancellationToken);
        if (project is null || project.WorkspaceId != caller.Workspace.Id)
            throw new RuleException(404, "Project not found.");
        if (project.ArchivedAt is not null)
            throw new RuleException(400, "The project is archived; restore it to import into it.");
        await requests.RequireRoomAsync(caller.Workspace.Id, cancellationToken);

        using (var zip = ArchiveZip.Open(request.Content))
            ArchiveZip.Inspect(zip, request.Content.Length);
        request.Content.Position = 0;

        var archive = Archive.ForImport(caller.Workspace.Id, project.Id, caller.User.Id,
            Documents.Files.FileNames.Clean(request.FileName, "archive.zip"), requests.Now, requests.ExpiresAt);
        // The row first: stored chunks belong to it.
        await archives.AddAsync(archive, cancellationToken);
        await archives.SaveChangesAsync(cancellationToken);
        try
        {
            await store.SaveAsync(archive, request.Content, cancellationToken);
            await requests.EnqueueAsync(archive, JobKind.ImportArchive, caller.User.Id, cancellationToken);
        }
        catch
        {
            await store.DeleteAsync(archive, CancellationToken.None);
            archives.Remove(archive);
            await archives.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        logger.LogInformation("Queued import {ArchiveId} into project {ProjectId} ({Bytes} bytes)", archive.Id, project.Id, archive.SizeBytes);
        return ArchiveView.Of(archive, urls);
    }
}

/// <summary>One of the caller's archives in the workspace (404 for anyone else's).</summary>
public sealed record GetArchiveQuery(string Sub, string WorkspaceSlug, Guid ArchiveId) : IRequest<ArchiveView>;

public sealed class GetArchiveQueryValidator : AbstractValidator<GetArchiveQuery>
{
    public GetArchiveQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.ArchiveId).NotEmpty();
    }
}

public sealed class GetArchiveQueryHandler(IUserRepository users, IAccessControlService access, IArchiveRepository archives, SignedArchiveUrls urls)
    : IRequestHandler<GetArchiveQuery, ArchiveView>
{
    public async Task<ArchiveView> Handle(GetArchiveQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        return ArchiveView.Of(await ArchiveLookup.RequireOwnAsync(archives, caller, request.ArchiveId, cancellationToken), urls);
    }
}

/// <summary>The caller's archives in the workspace, newest first (at most 50).</summary>
public sealed record ListArchivesQuery(string Sub, string WorkspaceSlug) : IRequest<IReadOnlyList<ArchiveView>>;

public sealed class ListArchivesQueryValidator : AbstractValidator<ListArchivesQuery>
{
    public ListArchivesQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
    }
}

public sealed class ListArchivesQueryHandler(IUserRepository users, IAccessControlService access, IArchiveRepository archives, SignedArchiveUrls urls)
    : IRequestHandler<ListArchivesQuery, IReadOnlyList<ArchiveView>>
{
    public const int Limit = 50;

    public async Task<IReadOnlyList<ArchiveView>> Handle(ListArchivesQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var list = await archives.ListByRequesterAsync(caller.Workspace.Id, caller.User.Id, Limit, cancellationToken);
        return list.Select(a => ArchiveView.Of(a, urls)).ToList();
    }
}

/// <summary>Deletes one of the caller's archives and its zip; 409 <c>archive-not-ready</c> while its job is queued or running.</summary>
public sealed record DeleteArchiveCommand(string Sub, string WorkspaceSlug, Guid ArchiveId) : IRequest;

public sealed class DeleteArchiveCommandValidator : AbstractValidator<DeleteArchiveCommand>
{
    public DeleteArchiveCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.ArchiveId).NotEmpty();
    }
}

public sealed class DeleteArchiveCommandHandler(
    IUserRepository users, IAccessControlService access, IArchiveRepository archives, ArchiveStore store) : IRequestHandler<DeleteArchiveCommand>
{
    public async Task Handle(DeleteArchiveCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var archive = await ArchiveLookup.RequireOwnAsync(archives, caller, request.ArchiveId, cancellationToken);
        if (!archive.IsFinished)
            throw new ArchiveNotReadyException("The archive's job is still running; delete it once it has finished.");
        await store.DeleteAsync(archive, cancellationToken);
        archives.Remove(archive);
        await archives.SaveChangesAsync(cancellationToken);
    }
}

public static class ArchiveLookup
{
    /// <exception cref="RuleException">404. No such archive in the caller's workspace, or someone else's.</exception>
    public static async Task<Archive> RequireOwnAsync(IArchiveRepository archives, WorkspaceCaller caller, Guid archiveId, CancellationToken cancellationToken)
    {
        var archive = await archives.GetByIdAsync(archiveId, cancellationToken);
        return archive is null || archive.WorkspaceId != caller.Workspace.Id || archive.RequestedByUserId != caller.User.Id
            ? throw new RuleException(404, "Archive not found.")
            : archive;
    }
}

/// <summary>
/// The zip of an export, for its signed download link (C48.5): no sign-in, the link is the key. 404 when the signature
/// is wrong or past its time, or the archive is gone, expired, not an export or not ready.
/// </summary>
public sealed record DownloadArchiveQuery(Guid ArchiveId, string? Exp, string? Sig) : IRequest<Archive>;

public sealed class DownloadArchiveQueryValidator : AbstractValidator<DownloadArchiveQuery>
{
    public DownloadArchiveQueryValidator() => RuleFor(x => x.ArchiveId).NotEmpty();
}

public sealed class DownloadArchiveQueryHandler(IArchiveRepository archives, SignedArchiveUrls urls, TimeProvider time)
    : IRequestHandler<DownloadArchiveQuery, Archive>
{
    public async Task<Archive> Handle(DownloadArchiveQuery request, CancellationToken cancellationToken)
    {
        if (!urls.IsValid(request.ArchiveId, request.Exp, request.Sig))
            throw new RuleException(404, "Archive not found.");
        var archive = await archives.GetByIdAsync(request.ArchiveId, cancellationToken);
        return archive is { Kind: ArchiveKind.Export, Status: ArchiveStatus.Succeeded, Storage: not null } && archive.ExpiresAt > time.GetUtcNow().UtcDateTime
            ? archive
            : throw new RuleException(404, "Archive not found.");
    }
}
