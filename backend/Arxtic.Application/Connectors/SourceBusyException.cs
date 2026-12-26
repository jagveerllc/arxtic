namespace Arxtic.Application.Connectors;

/// <summary>
/// The connector couldn't do its work now, through nobody's fault: the process's capacity for it is taken (every web
/// page extraction slot), or the provider is rate-limiting (a 429). The check reports
/// <see cref="Sources.SourceCheckOutcome.Busy"/> and is tried again later, after <see cref="RetryAfter"/> when the
/// provider said (CONTRACTS C31.3); nothing failed.
/// </summary>
public sealed class SourceBusyException(string message, TimeSpan? retryAfter = null, string? provider = null) : Exception(message)
{
    /// <summary>How long the provider asked to wait, or null.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : retryAfter;

    /// <summary>The provider's name for people when it is a rate limit (<c>Google</c>, <c>Slack</c>), or null.</summary>
    public string? Provider { get; } = provider;

    /// <summary>
    /// The provider answered 429 (or its own rate-limit code): the check is postponed by <paramref name="retryAfter"/>,
    /// at least a minute and at most 15; a longer wait fails the check instead.
    /// </summary>
    public static SourceBusyException RateLimited(string provider, TimeSpan? retryAfter) =>
        new($"{provider} is rate-limiting requests; the check will be retried.", retryAfter, provider);
}
