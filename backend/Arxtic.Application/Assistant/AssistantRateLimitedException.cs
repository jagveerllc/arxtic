using Arxtic.Domain.Assistant;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Assistant;

/// <summary>
/// 429 <c>rate-limited</c> (as every rate limit in the API answers): too many requests this hour, one already running,
/// or this server's assistant is busy. It says how long to wait (<c>Retry-After</c> and <c>retryAfter</c>).
/// </summary>
public sealed class AssistantRateLimitedException : ProblemException
{
    public AssistantRateLimitedException(string detail, int retryAfterSeconds)
        : base("rate-limited", 429, "Too many requests", detail)
    {
        RetryAfter = TimeSpan.FromSeconds(retryAfterSeconds);
        Extensions = new Dictionary<string, object?> { ["retryAfter"] = retryAfterSeconds };
    }

    /// <summary>
    /// The person's earlier request is still running. In the same workspace the problem names it (<c>runId</c>, and
    /// <c>documentId</c> for a request on a document), so a panel that lost it (a reload) can follow it again.
    /// </summary>
    public static AssistantRateLimitedException StillRunning(AssistantRun running, Guid workspaceId)
    {
        var extensions = new Dictionary<string, object?> { ["retryAfter"] = 5 };
        if (running.WorkspaceId == workspaceId)
        {
            extensions["runId"] = running.Id;
            if (running.DocumentId is { } documentId)
                extensions["documentId"] = documentId;
        }
        return new AssistantRateLimitedException("Your last assistant request is still running. Wait for it, or stop it.", 5)
        {
            Extensions = extensions
        };
    }
}
