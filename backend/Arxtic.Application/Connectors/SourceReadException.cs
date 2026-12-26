using System.Net;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Connectors;

/// <summary>
/// 422 <c>source-unreadable</c>: a source can't be read. The message says why, for the person who set it up.
/// </summary>
public class SourceReadException(string message, Exception? inner = null)
    : ProblemException("source-unreadable", 422, "The source can't be read", message, inner)
{
    /// <summary>For an answer that is an error.</summary>
    public static SourceReadException For(HttpStatusCode status) => new(status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            $"The source refused access ({(int)status}). It may need a sign-in, or not allow automatic reading.",
        HttpStatusCode.NotFound or HttpStatusCode.Gone => $"There is nothing at the source's address any more ({(int)status}).",
        HttpStatusCode.TooManyRequests => "The source limits how often it can be read (429).",
        >= HttpStatusCode.InternalServerError => $"The source has a problem of its own right now ({(int)status}).",
        _ => $"The source answered {(int)status} ({status})."
    });
}
