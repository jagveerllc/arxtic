using Arxtic.Application.LiveSections;
using Arxtic.Application.Pipeline.Runs;
using Arxtic.Application.Worker;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;

namespace Arxtic.Application.Pipeline;

/// <summary>Runs <see cref="JobKind.RunSection"/> jobs with <see cref="SectionRunner"/>. A job's workspace is its section's.</summary>
public sealed class RunSectionJobHandler(SectionRunner runner, ILiveSectionRepository sections, TimeProvider time) : IJobHandler
{
    public bool CanRun(UpdateJob job) => job.Kind == JobKind.RunSection;

    public Task RunAsync(UpdateJob job, CancellationToken cancellationToken) => runner.RunAsync(job, cancellationToken);

    /// <summary>
    /// The worker stopped mid-run (CONTRACTS C11): the section no longer shows Running. Failed for good, it
    /// shows Failing; queued again, it waits for the retry as it was.
    /// </summary>
    public async Task RecoveredAsync(UpdateJob job, CancellationToken cancellationToken)
    {
        if (await sections.GetByIdAsync(job.TargetId, cancellationToken) is not { RunStartedAt: not null } section)
            return;
        var now = time.GetUtcNow().UtcDateTime;
        await SectionWrites.SaveAsync(sections, [section], s =>
        {
            if (s.RunStartedAt is null)
                return;
            if (job.Status == UpdateJobStatus.Failed)
                s.FailRun("The run was interrupted.", final: true, now);
            else
                s.AbandonRun();
        }, cancellationToken);
    }

    public async Task<Guid?> GetWorkspaceIdAsync(UpdateJob job, CancellationToken cancellationToken) =>
        (await sections.GetByIdAsync(job.TargetId, cancellationToken))?.WorkspaceId;

    public async Task<Guid?> GetDocumentIdAsync(UpdateJob job, CancellationToken cancellationToken) =>
        (await sections.GetByIdAsync(job.TargetId, cancellationToken))?.DocumentId;
}
