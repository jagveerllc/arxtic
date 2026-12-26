using Arxtic.Application.Common;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.LiveSections;

/// <summary>409 <c>section-detached</c>: the section's node is no longer in its document, so it can't run or change.</summary>
public sealed class SectionDetachedException : ProblemException
{
    public const string ProblemType = "section-detached";

    public SectionDetachedException()
        : base(ProblemType, 409, "Section detached",
            "This live section is no longer in its document. Undo the deletion in the editor, or delete the section.")
    {
    }
}

/// <summary>422 <c>dependency-cycle</c>: the section would read itself through its upstream sections.</summary>
public sealed class DependencyCycleException : ProblemException
{
    public const string ProblemType = "dependency-cycle";

    public DependencyCycleException(Guid upstreamSectionId)
        : base(ProblemType, 422, "Dependency cycle",
            "This section can't read that section: it already reads this one, directly or through other sections.")
    {
        Extensions = new Dictionary<string, object?> { ["sectionId"] = upstreamSectionId };
    }
}
