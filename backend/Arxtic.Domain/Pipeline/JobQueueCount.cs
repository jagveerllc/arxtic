namespace Arxtic.Domain.Pipeline;

/// <summary>
/// The job queue of one kind at one moment: jobs a worker may claim now (<paramref name="Due"/>), queued jobs waiting
/// for a later time (a retry, a postponement or their schedule, <paramref name="Scheduled"/>), jobs running, and when
/// the longest-waiting due job became due (null when none is due).
/// </summary>
public sealed record JobQueueCount(JobKind Kind, int Due, int Scheduled, int Running, DateTime? OldestDueAtUtc);
