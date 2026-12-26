using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Worker;
using Arxtic.Domain.Archives;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Archives;

/// <summary>
/// The worker loop of the archive lane (C48.5): <c>Archives:MaxConcurrentJobs</c> exports and imports at once,
/// beside the pipeline's jobs, each canceled and failed after <see cref="MaxDuration"/>, and recovered when its worker
/// stopped <see cref="StuckTimeout"/> after it started.
/// </summary>
public sealed class ArchiveJobProcessorService(
    IServiceScopeFactory scopeFactory,
    IOptions<WorkerOptions> worker,
    IOptions<ArchivesOptions> archives,
    ILogger<ArchiveJobProcessorService> logger)
    : JobProcessorService(scopeFactory, worker, logger, JobLane.Archive, archives.Value.MaxConcurrentJobs, StuckTimeout, MaxDuration)
{
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(60);
    public static readonly TimeSpan StuckTimeout = TimeSpan.FromMinutes(75);
}

/// <summary>The parts both archive jobs share: loading the archive and its requester, progress, and failing well.</summary>
public abstract class ArchiveJobHandler(
    IArchiveRepository archives,
    IUpdateJobRepository jobs,
    IUserRepository users,
    IAccessControlService access,
    IOptions<ArchivesOptions> options,
    TimeProvider time,
    ILogger logger) : IJobHandler
{
    /// <summary>How often progress is saved at most, for the job's stream to read.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(1);

    /// <summary>What a failure says when its exception's message isn't for people (it could name internals).</summary>
    public const string GenericFailure = "Something went wrong on the server. Try again; if it keeps failing, ask your administrator.";

    protected abstract JobKind Kind { get; }

    /// <summary>The role the requester still needs when the job runs.</summary>
    protected abstract WorkspacePermission Permission(Archive archive);

    protected abstract string Phase { get; }

    public bool CanRun(UpdateJob job) => job.Kind == Kind;

    public async Task<Guid?> GetWorkspaceIdAsync(UpdateJob job, CancellationToken cancellationToken) =>
        (await archives.GetByIdAsync(job.TargetId, cancellationToken))?.WorkspaceId;

    public async Task<JobProgress?> GetProgressAsync(UpdateJob job, CancellationToken cancellationToken) =>
        await archives.GetByIdAsync(job.TargetId, cancellationToken) is { ItemsTotal: > 0 } archive
            ? new JobProgress(archive.ItemsDone, archive.ItemsTotal)
            : null;

    public async Task RecoveredAsync(UpdateJob job, CancellationToken cancellationToken)
    {
        if (job.Status != UpdateJobStatus.Failed || await archives.GetByIdAsync(job.TargetId, cancellationToken) is not { IsFinished: false } archive)
            return;
        archive.Fail(job.ErrorMessage ?? "The job stopped before it finished.", null, Now);
        Keep(archive);
        await AfterFailureAsync(archive, cancellationToken);
        await archives.SaveChangesAsync(cancellationToken);
    }

    public async Task RunAsync(UpdateJob job, CancellationToken cancellationToken)
    {
        var archive = await archives.GetByIdAsync(job.TargetId, cancellationToken);
        if (archive is null || archive.IsFinished)
            return; // Deleted or expired meanwhile, or a retry after it finished.

        var user = await users.GetByIdAsync(archive.RequestedByUserId, cancellationToken);
        var membership = user is null ? null : await access.GetMembershipAsync(user.Id, archive.WorkspaceId, cancellationToken);
        if (user is null || membership is null || !membership.Role.Allows(Permission(archive)))
            await FailAsync(archive, "The person who asked for this may no longer do it in this workspace.", cancellationToken);

        archive.Start(Now);
        job.SetPhase(Phase);
        if (!await jobs.TrySaveChangesAsync(cancellationToken)) return; // Superseded by recovery.
        await archives.SaveChangesAsync(cancellationToken);

        try
        {
            var saved = DateTime.MinValue;
            var report = await RunAsync(archive, new WorkspaceCaller(user!, membership!.Workspace, membership.Role), async (done, total) =>
            {
                archive.Progress(done, total);
                if (done >= total || Now - saved >= ProgressInterval)
                {
                    await archives.SaveChangesAsync(cancellationToken);
                    saved = Now;
                }
            }, cancellationToken);
            archive.Succeed(report, Now);
            Keep(archive);
            await archives.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is ProblemException { Status: >= 400 and < 500 })
        {
            // The archive, the project or the requester's plan refuses it: a retry would fail the same way.
            await FailAsync(archive, ex.Message, cancellationToken);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or JobFailedException))
        {
            // The last attempt: the archive fails with the job. Before that the job is retried and the archive stays running.
            if (job.AttemptCount >= job.MaxAttempts)
            {
                logger.LogError(ex, "Archive {ArchiveId} failed", archive.Id);
                archive.Fail(ex is ProblemException problem ? problem.Message : GenericFailure, null, Now);
                Keep(archive);
                await AfterFailureAsync(archive, CancellationToken.None);
                await archives.SaveChangesAsync(CancellationToken.None);
            }
            throw;
        }
    }

    /// <summary>Does the work; returns the report. Progress goes to <paramref name="progress"/> (done, total).</summary>
    protected abstract Task<ArchiveReport> RunAsync(Archive archive, WorkspaceCaller caller, Func<int, int, Task> progress, CancellationToken cancellationToken);

    /// <summary>Tidies up after a failure (an import's upload goes); the archive is saved after.</summary>
    protected virtual Task AfterFailureAsync(Archive archive, CancellationToken cancellationToken) => Task.CompletedTask;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>A finished archive is kept <c>Archives:RetentionHours</c> from when it finished.</summary>
    private void Keep(Archive archive) => archive.KeepUntil(Now.AddHours(options.Value.RetentionHours));

    private async Task FailAsync(Archive archive, string message, CancellationToken cancellationToken)
    {
        archive.Fail(message, null, Now);
        Keep(archive);
        await AfterFailureAsync(archive, CancellationToken.None);
        await archives.SaveChangesAsync(CancellationToken.None);
        throw new JobFailedException(message);
    }

    /// <summary>A temporary file for the zip, removed when it is closed.</summary>
    protected static FileStream TemporaryZip(Archive archive) => new(
        Path.Combine(Path.GetTempPath(), $"arxtic-archive-{archive.Id:N}-{Guid.NewGuid():N}.zip"),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
}

/// <summary>Runs an export (C48.1): the zip is written to a temporary file, then stored as the archive's.</summary>
public sealed class ExportArchiveJobHandler(
    IArchiveRepository archives,
    IUpdateJobRepository jobs,
    IUserRepository users,
    IAccessControlService access,
    ArchiveExporter exporter,
    ArchiveStore store,
    IOptions<ArchivesOptions> options,
    TimeProvider time,
    ILogger<ExportArchiveJobHandler> logger) : ArchiveJobHandler(archives, jobs, users, access, options, time, logger)
{
    protected override JobKind Kind => JobKind.ExportArchive;
    protected override string Phase => "exporting";

    protected override WorkspacePermission Permission(Archive archive) =>
        archive.Scope == ArchiveScope.Workspace ? WorkspacePermission.ManageSettings : WorkspacePermission.Read;

    protected override async Task<ArchiveReport> RunAsync(Archive archive, WorkspaceCaller caller, Func<int, int, Task> progress, CancellationToken cancellationToken)
    {
        await using var file = TemporaryZip(archive);
        var report = await exporter.ExportAsync(archive, caller, file, progress, cancellationToken);
        file.Position = 0;
        await store.SaveAsync(archive, file, cancellationToken);
        return report;
    }
}

/// <summary>Runs an import (C48.2): the upload is copied to a temporary file to read, and removed once the import ends.</summary>
public sealed class ImportArchiveJobHandler(
    IArchiveRepository archives,
    IUpdateJobRepository jobs,
    IUserRepository users,
    IAccessControlService access,
    IProjectRepository projects,
    ArchiveImporter importer,
    ArchiveStore store,
    IOptions<ArchivesOptions> options,
    TimeProvider time,
    ILogger<ImportArchiveJobHandler> logger) : ArchiveJobHandler(archives, jobs, users, access, options, time, logger)
{
    protected override JobKind Kind => JobKind.ImportArchive;
    protected override string Phase => "importing";
    protected override WorkspacePermission Permission(Archive archive) => WorkspacePermission.EditContent;

    protected override async Task<ArchiveReport> RunAsync(Archive archive, WorkspaceCaller caller, Func<int, int, Task> progress, CancellationToken cancellationToken)
    {
        var project = archive.ProjectId is { } id ? await projects.GetByIdAsync(id, cancellationToken) : null;
        if (project is null || project.WorkspaceId != archive.WorkspaceId)
            throw new RuleException(404, "The project is gone.");
        if (project.ArchivedAt is not null)
            throw new RuleException(404, "The project was archived; restore it to import into it.");

        await using var file = TemporaryZip(archive);
        await store.CopyToAsync(archive, file, cancellationToken);
        file.Position = 0;
        ArchiveReport report;
        using (var zip = ArchiveZip.Open(file))
            report = await importer.ImportAsync(archive, caller, project, zip, file.Length, progress, cancellationToken);
        await store.DeleteAsync(archive, cancellationToken);
        return report;
    }

    protected override Task AfterFailureAsync(Archive archive, CancellationToken cancellationToken) => store.DeleteAsync(archive, cancellationToken);
}
