using Jagveer.Platform.Contracts.Problems;
using System;

namespace Arxtic.Domain.Pipeline;

/// <summary>
/// A queued or in-progress background job, such as checking a source or running a live section (<see cref="Kind"/>). Jobs are
/// claimed by the background processor using optimistic concurrency. At most one job of a kind per target is queued
/// or running at a time (<see cref="IUpdateJobRepository.EnqueueAsync"/>).
/// </summary>
public class UpdateJob
{
    public Guid Id { get; private set; }

    public JobKind Kind { get; private set; }

    /// <summary>What the job works on: a source, a live section or a document, as its <see cref="JobKind"/> says.</summary>
    public Guid TargetId { get; private set; }

    public TriggerType Trigger { get; private set; }
    public DateTime ScheduledFor { get; private set; }
    public UpdateJobStatus Status { get; private set; }
    public string? LockedBy { get; private set; }
    public int AttemptCount { get; private set; }
    public int MaxAttempts { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime? StartedAtUtc { get; private set; }

    /// <summary>
    /// When the worker running this attempt last said it was alive (C11), or null before its first beat. Stuck-job
    /// recovery measures from this, else from <see cref="StartedAtUtc"/>, so a long job on a live worker is never run
    /// twice at once.
    /// </summary>
    public DateTime? HeartbeatAtUtc { get; private set; }
    public DateTime? CompletedAtUtc { get; private set; }
    public string? ErrorMessage { get; private set; }
    public string? Phase { get; private set; }
    public Guid? RequestedByUserId { get; private set; }

    /// <summary>How many times the job was postponed (<see cref="Postpone"/>) since it was queued.</summary>
    public int Postponements { get; private set; }

    /// <summary>Done, failed or canceled.</summary>
    public bool IsFinished => Status is UpdateJobStatus.Done or UpdateJobStatus.Failed or UpdateJobStatus.Canceled;

    private UpdateJob() { } // For EF Core

    public UpdateJob(JobKind kind, Guid targetId, TriggerType trigger, DateTime scheduledFor, Guid? requestedByUserId = null)
    {
        if (targetId == Guid.Empty)
            throw new ArgumentException("Target id is required", nameof(targetId));
        if (!Enum.IsDefined(kind))
            throw new RuleException(400, "Unknown job kind");

        Id = Guid.NewGuid();
        Kind = kind;
        TargetId = targetId;
        Trigger = trigger;
        ScheduledFor = scheduledFor;
        Status = UpdateJobStatus.Queued;
        LockedBy = null;
        AttemptCount = 0;
        MaxAttempts = 3;
        CreatedAtUtc = DateTime.UtcNow;
        StartedAtUtc = null;
        CompletedAtUtc = null;
        ErrorMessage = null;
        RequestedByUserId = requestedByUserId;
    }

    /// <summary>
    /// Claim this job for processing. Record the attempt in the same write as the lock and status.
    /// </summary>
    public void Claim(string lockId)
    {
        if (string.IsNullOrWhiteSpace(lockId))
            throw new ArgumentException("Lock id is required", nameof(lockId));
        if (lockId.Length > 200)
            throw new ArgumentException("Lock id must be 200 characters or less", nameof(lockId));
        if (Status != UpdateJobStatus.Queued)
            throw new InvalidOperationException($"Cannot claim a job with status {Status}");

        LockedBy = lockId;
        Status = UpdateJobStatus.Running;
        StartedAtUtc = DateTime.UtcNow;
        HeartbeatAtUtc = null;
        AttemptCount++;
    }

    /// <summary>
    /// Mark the job as successfully completed.
    /// </summary>
    public void MarkDone()
    {
        if (Status != UpdateJobStatus.Running)
            throw new InvalidOperationException($"Cannot mark job as done from status {Status}");

        Status = UpdateJobStatus.Done;
        CompletedAtUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Mark the job as failed with an error message.
    /// </summary>
    public void MarkFailed(string error)
    {
        if (string.IsNullOrWhiteSpace(error))
            throw new RuleException(400, "Error message is required");

        if (error.Length > 2000)
            error = error[..2000];

        Status = UpdateJobStatus.Failed;
        ErrorMessage = error;
        CompletedAtUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Cancel the job. Only queued or running jobs can be canceled.
    /// </summary>
    public void Cancel()
    {
        if (Status == UpdateJobStatus.Done || Status == UpdateJobStatus.Canceled)
            throw new RuleException(409, "This work has ended already.");

        Status = UpdateJobStatus.Canceled;
        CompletedAtUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Requeue with exponential backoff while attempts remain. Marks failed once exhausted.
    /// Returns true when the job was requeued.
    /// </summary>
    public bool ScheduleRetry(string error)
    {
        if (AttemptCount >= MaxAttempts)
        {
            MarkFailed(error);
            return false;
        }

        var minutes = Math.Min(30d, Math.Pow(2, Math.Max(1, AttemptCount)));
        Status = UpdateJobStatus.Queued;
        LockedBy = null;
        StartedAtUtc = null;
        HeartbeatAtUtc = null;
        CompletedAtUtc = null;
        ScheduledFor = DateTime.UtcNow.AddMinutes(minutes);
        ErrorMessage = error.Length > 2000 ? error[..2000] : error;
        return true;
    }

    /// <summary>
    /// Puts a running job back in the queue until <paramref name="untilUtc"/> without using up an attempt: the work
    /// couldn't start (for example every web page extraction slot was taken), which isn't a failure. Gives back the
    /// attempt the processor counted when it claimed the job.
    /// </summary>
    public void Postpone(DateTime untilUtc)
    {
        if (Status != UpdateJobStatus.Running)
            throw new InvalidOperationException($"Cannot postpone a job with status {Status}");

        AttemptCount = Math.Max(0, AttemptCount - 1);
        Postponements++;
        Status = UpdateJobStatus.Queued;
        LockedBy = null;
        StartedAtUtc = null;
        HeartbeatAtUtc = null;
        CompletedAtUtc = null;
        Phase = null;
        ScheduledFor = untilUtc;
    }

    /// <summary>
    /// A request for the same work as this queued job. Only a manual request (Update now) changes it: it takes over
    /// the trigger and requester (who is then charged), and brings the job forward to <paramref name="scheduledFor"/>
    /// unless the job is waiting out a retry or a postponement.
    /// </summary>
    public void MergeRequest(TriggerType trigger, DateTime scheduledFor, Guid? requestedByUserId)
    {
        if (Status != UpdateJobStatus.Queued || trigger != TriggerType.Manual)
            return;
        if (scheduledFor < ScheduledFor && AttemptCount == 0 && Postponements == 0)
            ScheduledFor = scheduledFor;
        Trigger = trigger;
        RequestedByUserId = requestedByUserId ?? RequestedByUserId;
    }

    /// <summary>
    /// A worker claimed the job and then disappeared. Retry or fail using the attempt already counted.
    /// </summary>
    public void RecoverFromStuck(string reason) =>
        ScheduleRetry(string.IsNullOrWhiteSpace(reason) ? "Job exceeded the running time limit." : reason);

    /// <summary>
    /// Update the current phase, which the progress stream reports (e.g. checking_sources, calling_llm, applying).
    /// </summary>
    public void SetPhase(string phase)
    {
        Phase = phase;
    }
}
