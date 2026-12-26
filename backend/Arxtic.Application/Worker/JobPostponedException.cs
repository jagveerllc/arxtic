namespace Arxtic.Application.Worker;

/// <summary>
/// Thrown by an <see cref="IJobHandler"/> when the work can't start yet but nothing is wrong with it (a busy resource,
/// content that hasn't arrived). The processor queues the job again after <see cref="Delay"/> without using up an
/// attempt or recording an error.
/// </summary>
public sealed class JobPostponedException(TimeSpan delay, string reason) : Exception(reason)
{
    public TimeSpan Delay { get; } = delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
}
