using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Ai;

namespace Arxtic.Application.Tools;

/// <summary>
/// What went wrong in a command or query, as a tool's refusal (CONTRACTS C26.1): the same as the API would answer. A fault
/// on the server says nothing more than that.
/// </summary>
public static class ToolErrorMap
{
    public static ToolException From(Exception exception) => exception switch
    {
        ToolException tool => tool,
        ValidationException invalid => new ToolException(ToolErrors.InvalidInput,
            invalid.Errors.FirstOrDefault()?.ErrorMessage ?? "The input isn't valid."),
        CollabRequestException refusal => FromProblem(refusal.ToProblem()),
        ProblemException problem => FromProblem(problem),
        _ => new ToolException(ToolErrors.Internal, "Something went wrong on the server.")
    };

    private static ToolException FromProblem(ProblemException problem)
    {
        var code = problem switch
        {
            FeatureDisabledException => ToolErrors.AiUnavailable,
            CollabUnavailableException => ToolErrors.CollabUnavailable,
            FeatureNotIncludedException => ToolErrors.FeatureNotIncluded,
            _ when ToolErrors.All.Contains(problem.Code) => problem.Code,
            _ => problem.Status switch
            {
                404 => ToolErrors.NotFound,
                403 => ToolErrors.Forbidden,
                409 => ToolErrors.Conflict,
                402 => ToolErrors.LimitReached,
                429 => ToolErrors.RateLimited,
                400 or 413 or 422 => ToolErrors.InvalidInput,
                _ => ToolErrors.Internal
            }
        };
        // A server-side problem's detail can say what failed upstream; a refusal's is meant for the caller.
        var message = code == ToolErrors.AiUnavailable ? "AI is turned off on this server." : code == ToolErrors.Internal ? "Something went wrong on the server; try again later." : problem.Message;
        return new ToolException(code, message);
    }
}
