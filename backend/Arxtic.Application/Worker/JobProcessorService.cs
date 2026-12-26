using System.Diagnostics;
using Arxtic.Application.Common;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Usage;
using Arxtic.Domain.Pipeline;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Worker;

/// <summary>
/// Polls queued jobs and runs each with the <see cref="IJobHandler"/> that accepts it. Honors the host stopping
/// token. Recovers jobs left in Running past the stuck timeout, retries failures with backoff until MaxAttempts,
/// and queues a postponed job again (<see cref="JobPostponedException"/>). It keeps claiming while jobs are waiting, and waits <c>Worker:PollIntervalMs</c> only when none is;
/// <c>Worker:MaxConcurrentJobs</c> loops run side by side (one by default). While a handler runs, the job's heartbeat
/// is written every quarter of the stuck timeout (C11), so only a job whose worker went silent is recovered.
/// </summary>
public class JobProcessorService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly WorkerOptions _options;
    private readonly ILogger _logger;
    private readonly string _lockId;
    private readonly JobLane _lane;
    private readonly int _workers;
    private readonly TimeSpan _stuckTimeout;
    private readonly TimeSpan? _maxDuration;
    private readonly TimeProvider _time;

    public JobProcessorService(
        IServiceScopeFactory scopeFactory,
        IOptions<WorkerOptions> options,
        ILogger<JobProcessorService> logger,
        TimeProvider? time = null)
        : this(scopeFactory, options, logger, JobLane.Pipeline, options.Value.MaxConcurrentJobs, options.Value.StuckJobTimeout,
            maxDuration: null, time)
    {
    }

    /// <summary>
    /// A processor for one <paramref name="lane"/> of jobs (C11): <paramref name="workers"/> loops, jobs running longer
    /// than <paramref name="stuckTimeout"/> recovered, and with <paramref name="maxDuration"/> a job's run canceled
    /// after that long and the job failed (its handler then puts its target in order, as after a recovery).
    /// </summary>
    protected JobProcessorService(
        IServiceScopeFactory scopeFactory,
        IOptions<WorkerOptions> options,
        ILogger logger,
        JobLane lane,
        int workers,
        TimeSpan stuckTimeout,
        TimeSpan? maxDuration,
        TimeProvider? time = null)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
        _lane = lane;
        _workers = Math.Clamp(workers, 1, WorkerOptions.MaxConcurrentJobsLimit);
        _stuckTimeout = stuckTimeout;
        _maxDuration = maxDuration;
        _time = time ?? TimeProvider.System;
        _lockId = $"worker-{Environment.MachineName}-{Guid.NewGuid():N}";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workers = _workers;
        _logger.LogInformation(
            "JobProcessorService ({Lane}) starting with poll interval {PollIntervalMs}ms, {Workers} at a time, lock id {LockId}",
            _lane, _options.PollIntervalMs, workers, _lockId);

        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => RunLoopAsync(stoppingToken)));

        _logger.LogInformation("JobProcessorService stopping");
    }

    /// <summary>Runs jobs one after another while there are any, then waits a poll interval.</summary>
    private async Task RunLoopAsync(CancellationToken stoppingToken)
    {
        const string step = "look for the next job";
        var tries = new FailedTries(_time, _logger);
        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = false;
            try
            {
                processed = await ProcessCycleAsync(stoppingToken);
                tries.Worked(step);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                tries.Failed(step, ex);
            }
            if (processed)
                continue;

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(_options.PollIntervalMs), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Recovers stuck jobs, then claims and runs at most one queued job. Returns whether it ran one.</summary>
    public async Task<bool> ProcessCycleAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var jobRepository = scope.ServiceProvider.GetRequiredService<IUpdateJobRepository>();
        var handlers = scope.ServiceProvider.GetServices<IJobHandler>().ToList();

        await RecoverStuckJobsAsync(jobRepository, handlers, cancellationToken);

        var job = await jobRepository.ClaimNextJobAsync(_lockId, _lane, cancellationToken);
        if (job is null)
            return false;

        _logger.LogInformation(
            "Processing job {JobId} for target {TargetId} (attempt {AttemptCount}/{MaxAttempts})",
            job.Id, job.TargetId, job.AttemptCount, job.MaxAttempts);

        var started = Stopwatch.GetTimestamp();
        var outcome = "failed";
        using var activity = ArxticTelemetry.ActivitySource.StartActivity($"job {ArxticTelemetry.Tag(job.Kind)}");
        activity?.SetTag("arxtic.job.id", job.Id.ToString());
        activity?.SetTag("arxtic.job.kind", ArxticTelemetry.Tag(job.Kind));
        activity?.SetTag("arxtic.job.attempt", job.AttemptCount);

        async Task<bool> SaveOutcomeAsync()
        {
            // The outcome may already include external effects. Don't lose it as the host stops.
            using var save = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (!await jobRepository.TrySaveChangesAsync(save.Token))
            {
                outcome = "superseded";
                _logger.LogInformation("Job {JobId} was recovered or changed while running; discarding the old outcome", job.Id);
                return false;
            }
            return true;
        }

        try
        {
            var handler = handlers.FirstOrDefault(h => h.CanRun(job));
            if (handler is null)
            {
                // A kind this worker doesn't know: retrying can't help.
                _logger.LogWarning("Job {JobId} for target {TargetId} has no handler; failing it", job.Id, job.TargetId);
                job.MarkFailed("This worker has no handler for the job.");
                if (await SaveOutcomeAsync())
                    outcome = "no_handler";
                return true;
            }

            using (var limit = _maxDuration is { } most ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null)
            using (var beating = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit?.CancelAfter(_maxDuration!.Value);
                var heartbeat = BeatWhileRunningAsync(job.Id, job.AttemptCount, beating.Token);
                try
                {
                    await handler.RunAsync(job, limit?.Token ?? cancellationToken);
                }
                catch (OperationCanceledException) when (limit is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning("Job {JobId} for target {TargetId} ran longer than {Minutes} minutes; failing it",
                        job.Id, job.TargetId, _maxDuration!.Value.TotalMinutes);
                    job.MarkFailed($"The job ran longer than {_maxDuration.Value.TotalMinutes:0} minutes.");
                    if (await SaveOutcomeAsync())
                        await TryRecoveredAsync(handler, job, cancellationToken);
                    return true;
                }
                finally
                {
                    await beating.CancelAsync();
                    await heartbeat;
                }
            }

            job.MarkDone();
            if (!await SaveOutcomeAsync())
                return true;
            outcome = "done";

            _logger.LogInformation("Job {JobId} completed successfully for target {TargetId}", job.Id, job.TargetId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && job.Status == UpdateJobStatus.Running)
        {
            // Hand back a stopped attempt now instead of waiting for the stuck-job timeout.
            job.Postpone(_time.GetUtcNow().UtcDateTime);
            if (await SaveOutcomeAsync()) outcome = "postponed";
            throw;
        }
        catch (JobPostponedException postponed)
        {
            // Not a failure: the attempt isn't counted and no error is recorded.
            job.Postpone(_time.GetUtcNow().UtcDateTime + postponed.Delay);
            if (!await SaveOutcomeAsync())
                return true;
            outcome = "postponed";
            _logger.LogInformation("Postponed job {JobId} for target {TargetId} until {ScheduledFor}: {Reason}",
                job.Id, job.TargetId, job.ScheduledFor, postponed.Message);
        }
        catch (JobFailedException ex)
        {
            // The handler recorded the failure on its target; a retry would fail the same way.
            _logger.LogWarning("Job {JobId} for target {TargetId} failed: {Message}", job.Id, job.TargetId, ex.Message);
            job.MarkFailed(ex.Message);
            await SaveOutcomeAsync();
        }
        catch (ProblemException ex) when (IsPermanent(ex))
        {
            // Not entitled, or no budget: a retry would fail the same way.
            _logger.LogWarning("Job {JobId} for target {TargetId} refused: {Problem}: {Message}",
                job.Id, job.TargetId, ex.Code, ex.Message);
            job.MarkFailed(ex.Message);
            if (await SaveOutcomeAsync())
                outcome = "refused";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex,
                "Job {JobId} failed for target {TargetId}: {ErrorMessage}",
                job.Id, job.TargetId, ex.Message);

            try
            {
                var requeued = job.ScheduleRetry(ex.Message);
                if (!await SaveOutcomeAsync())
                    return true;
                outcome = requeued ? "retried" : "failed";
                if (requeued)
                {
                    _logger.LogInformation(
                        "Requeued job {JobId} for attempt {AttemptCount}/{MaxAttempts} at {ScheduledFor}",
                        job.Id, job.AttemptCount + 1, job.MaxAttempts, job.ScheduledFor);
                }
            }
            catch (Exception saveEx)
            {
                _logger.LogError(saveEx, "Failed to persist failure state for job {JobId}", job.Id);
            }
        }
        finally
        {
            var tags = new TagList { { "arxtic.job.kind", ArxticTelemetry.Tag(job.Kind) }, { "arxtic.job.outcome", outcome } };
            ArxticTelemetry.Jobs.Add(1, tags);
            ArxticTelemetry.JobDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
            activity?.SetTag("arxtic.job.outcome", outcome);
            if (outcome is "failed" or "retried")
                activity?.SetStatus(ActivityStatusCode.Error);
        }
        return true;
    }

    /// <summary>
    /// 402 and 403 problems (limits, features, usage, product) and a usage request the control plane rejected don't
    /// change on retry; 503 ones do.
    /// </summary>
    private static bool IsPermanent(ProblemException ex) => ex.Status is 402 or 403 || ex is UsageRejectedException;

    private async Task RecoverStuckJobsAsync(
        IUpdateJobRepository jobRepository, IReadOnlyList<IJobHandler> handlers, CancellationToken cancellationToken)
    {
        var timeout = _stuckTimeout;
        var cutoff = _time.GetUtcNow().UtcDateTime - timeout;
        var stuck = await jobRepository.ListStuckRunningAsync(cutoff, _lane, cancellationToken);
        if (stuck.Count == 0)
            return;

        foreach (var job in stuck)
        {
            job.RecoverFromStuck($"The job's worker went silent for {timeout.TotalMinutes:0} minutes.");
            // One at a time: another worker may recover (or the job's own worker finish) the same job meanwhile.
            // The outcome may already include external effects. Don't lose it as the host stops.
            using var save = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (!await jobRepository.TrySaveChangesAsync(save.Token))
            {
                _logger.LogInformation("Stuck job {JobId} was recovered or finished by another worker meanwhile", job.Id);
                continue;
            }
            _logger.LogWarning(
                "Recovered stuck job {JobId} (status {Status}, attempts {AttemptCount}/{MaxAttempts})",
                job.Id, job.Status, job.AttemptCount, job.MaxAttempts);
            if (handlers.FirstOrDefault(h => h.CanRun(job)) is { } handler)
                await TryRecoveredAsync(handler, job, cancellationToken);
        }
    }

    /// <summary>How often a running job's heartbeat is written: a quarter of the stuck timeout.</summary>
    public static TimeSpan HeartbeatInterval(TimeSpan stuckTimeout) => stuckTimeout / 4;

    /// <summary>
    /// Writes the job's heartbeat until <paramref name="cancellationToken"/> stops it (the handler returned) or the job is
    /// no longer this attempt's. A failed write is logged and tried again at the next beat.
    /// </summary>
    private async Task BeatWhileRunningAsync(Guid jobId, int attempt, CancellationToken cancellationToken)
    {
        var interval = HeartbeatInterval(_stuckTimeout);
        try
        {
            while (true)
            {
                await Task.Delay(interval, _time, cancellationToken);
                using var scope = _scopeFactory.CreateScope();
                var jobs = scope.ServiceProvider.GetRequiredService<IUpdateJobRepository>();
                try
                {
                    if (!await jobs.BeatAsync(jobId, _lockId, attempt, _time.GetUtcNow().UtcDateTime, cancellationToken))
                        return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Couldn't write the heartbeat of job {JobId}; trying again in {Interval}", jobId, interval);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task TryRecoveredAsync(IJobHandler handler, UpdateJob job, CancellationToken cancellationToken)
    {
        try
        {
            await handler.RecoveredAsync(job, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Couldn't put the target of recovered job {JobId} back in order", job.Id);
        }
    }
}
