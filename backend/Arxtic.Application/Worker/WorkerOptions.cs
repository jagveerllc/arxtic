using Microsoft.Extensions.Options;

namespace Arxtic.Application.Worker;

/// <summary>
/// Configuration options for background worker services.
/// </summary>
public sealed class WorkerOptions
{
    /// <summary>
    /// Interval in milliseconds between job polling cycles.
    /// Default: 5000 (5 seconds).
    /// </summary>
    public int PollIntervalMs { get; set; } = 5000;

    /// <summary>
    /// Interval in milliseconds between schedule sweep cycles.
    /// Default: 60000 (1 minute).
    /// </summary>
    public int SweepIntervalMs { get; set; } = 60000;

    /// <summary>
    /// A running job whose worker wrote no heartbeat for this long is requeued or failed. 0 or less means the default,
    /// 15 minutes.
    /// </summary>
    public int StuckJobTimeoutMinutes { get; set; } = 15;

    /// <summary>The timeout in effect: <see cref="StuckJobTimeoutMinutes"/>, or 15 minutes when that is 0 or less.</summary>
    public TimeSpan StuckJobTimeout => TimeSpan.FromMinutes(StuckJobTimeoutMinutes > 0 ? StuckJobTimeoutMinutes : 15);

    /// <summary>
    /// Minimum wait before the sweep enqueues another job after a failure.
    /// </summary>
    public int FailureBackoffMinutes { get; set; } = 15;

    /// <summary>How many jobs one worker process runs at once. 1 to <see cref="MaxConcurrentJobsLimit"/>.</summary>
    public int MaxConcurrentJobs { get; set; } = 1;

    public const int MaxConcurrentJobsLimit = 16;
}

/// <summary>Fails startup when <see cref="WorkerOptions.MaxConcurrentJobs"/> is out of range.</summary>
public sealed class WorkerOptionsValidator : IValidateOptions<WorkerOptions>
{
    public ValidateOptionsResult Validate(string? name, WorkerOptions options) =>
        options.MaxConcurrentJobs is >= 1 and <= WorkerOptions.MaxConcurrentJobsLimit
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"Worker:MaxConcurrentJobs must be 1 to {WorkerOptions.MaxConcurrentJobsLimit}, not {options.MaxConcurrentJobs}.");
}
