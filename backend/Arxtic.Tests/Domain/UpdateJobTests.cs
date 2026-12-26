using Arxtic.Domain.Pipeline;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Xunit;

namespace Arxtic.Tests.Domain;

public class UpdateJobTests
{
    private static readonly Guid ValidTargetId = Guid.NewGuid();

    [Fact]
    public void Constructor_ValidInput_CreatesJob()
    {
        var scheduledFor = DateTime.UtcNow;
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, scheduledFor);

        job.Id.Should().NotBeEmpty();
        job.TargetId.Should().Be(ValidTargetId);
        job.Trigger.Should().Be(TriggerType.Manual);
        job.Kind.Should().Be(JobKind.RunSection);
        job.ScheduledFor.Should().Be(scheduledFor);
        job.Status.Should().Be(UpdateJobStatus.Queued);
        job.LockedBy.Should().BeNull();
        job.AttemptCount.Should().Be(0);
        job.MaxAttempts.Should().Be(3);
    }

    [Fact]
    public void Constructor_EmptyTargetId_Throws()
    {
        var act = () => new UpdateJob(JobKind.RunSection, Guid.Empty, TriggerType.Manual, DateTime.UtcNow);

        act.Should().Throw<ArgumentException>().WithParameterName("targetId");
    }

    [Fact]
    public void Claim_ValidLockId_TransitionsToRunning()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Schedule, DateTime.UtcNow);

        job.Claim("worker-1");

        job.Status.Should().Be(UpdateJobStatus.Running);
        job.LockedBy.Should().Be("worker-1");
        job.StartedAtUtc.Should().NotBeNull();
        job.AttemptCount.Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Claim_EmptyLockId_Throws(string? lockId)
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, DateTime.UtcNow);

        var act = () => job.Claim(lockId!);

        act.Should().Throw<ArgumentException>().WithParameterName("lockId");
    }

    [Fact]
    public void Claim_AlreadyRunning_Throws()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, DateTime.UtcNow);
        job.Claim("worker-1");

        var act = () => job.Claim("worker-2");

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void MarkDone_RunningJob_TransitionsToDone()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, DateTime.UtcNow);
        job.Claim("worker-1");

        job.MarkDone();

        job.Status.Should().Be(UpdateJobStatus.Done);
        job.CompletedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public void MarkDone_QueuedJob_Throws()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, DateTime.UtcNow);

        var act = () => job.MarkDone();

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void MarkFailed_SetsErrorAndStatus()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, DateTime.UtcNow);
        job.Claim("worker-1");

        job.MarkFailed("Connection timeout");

        job.Status.Should().Be(UpdateJobStatus.Failed);
        job.ErrorMessage.Should().Be("Connection timeout");
        job.CompletedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public void MarkFailed_TruncatesLongErrorMessage()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, DateTime.UtcNow);
        job.Claim("worker-1");

        job.MarkFailed(new string('x', 3000));

        job.ErrorMessage.Should().HaveLength(2000);
    }

    [Fact]
    public void Cancel_QueuedJob_TransitionsToCanceled()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, DateTime.UtcNow);

        job.Cancel();

        job.Status.Should().Be(UpdateJobStatus.Canceled);
    }

    [Fact]
    public void Cancel_DoneJob_Throws()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, DateTime.UtcNow);
        job.Claim("worker-1");
        job.MarkDone();

        var act = () => job.Cancel();

        act.Should().Throw<RuleException>();
    }

    [Fact]
    public void APostponedAttempt_IsRefundedBeforeTheNextClaim()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, DateTime.UtcNow);

        job.Claim("worker-1");
        job.Postpone(DateTime.UtcNow);
        job.AttemptCount.Should().Be(0);
        job.Claim("worker-2");

        job.AttemptCount.Should().Be(1);
    }

    [Fact]
    public void ScheduleRetry_BeforeMaxAttempts_RequeuesWithLaterSchedule()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, DateTime.UtcNow, Guid.NewGuid());
        job.Claim("worker-1");

        var requeued = job.ScheduleRetry("transient");

        requeued.Should().BeTrue();
        job.Status.Should().Be(UpdateJobStatus.Queued);
        job.LockedBy.Should().BeNull();
        job.ScheduledFor.Should().BeAfter(DateTime.UtcNow);
        job.RequestedByUserId.Should().NotBeNull();
    }

    [Fact]
    public void ScheduleRetry_WhenAttemptsExhausted_MarksFailed()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Manual, DateTime.UtcNow);
        for (var i = 1; i < job.MaxAttempts; i++)
        {
            job.Claim("worker-1");
            job.ScheduleRetry("transient").Should().BeTrue();
        }
        job.Claim("worker-1");

        var requeued = job.ScheduleRetry("gave up");

        requeued.Should().BeFalse();
        job.Status.Should().Be(UpdateJobStatus.Failed);
        job.ErrorMessage.Should().Be("gave up");
    }

    [Fact]
    public void RecoverFromStuck_RequeuesUntilTheLastAttempt()
    {
        var job = new UpdateJob(JobKind.RunSection, ValidTargetId, TriggerType.Schedule, DateTime.UtcNow);
        for (var attempt = 1; attempt <= job.MaxAttempts; attempt++)
        {
            job.Claim("worker-1");
            job.RecoverFromStuck("stuck");
            job.AttemptCount.Should().Be(attempt);
            job.Status.Should().Be(attempt == job.MaxAttempts ? UpdateJobStatus.Failed : UpdateJobStatus.Queued);
        }
    }
}
