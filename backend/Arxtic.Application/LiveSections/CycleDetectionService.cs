using Arxtic.Domain.LiveSections;

namespace Arxtic.Application.LiveSections;

/// <summary>
/// Keeps live sections from reading each other in a circle. Before a section gets new inputs, it checks whether one of them
/// already reads the section, directly or through others.
/// </summary>
public sealed class CycleDetectionService(ILiveSectionRepository sections)
{
    /// <summary>
    /// The first of <paramref name="upstreamSectionIds"/> that would make a cycle if <paramref name="sectionId"/>
    /// read it, given the workspace's other dependencies (the section's own current ones are replaced), or null.
    /// </summary>
    public async Task<Guid?> FindCycleAsync(
        Guid workspaceId, Guid sectionId, IReadOnlyCollection<Guid> upstreamSectionIds, CancellationToken cancellationToken)
    {
        if (upstreamSectionIds.Count == 0)
            return null;
        var edges = await sections.ListSectionEdgesAsync(workspaceId, cancellationToken);
        return FindCycle(
            edges.Where(e => e.SectionId != sectionId).Select(e => (e.SectionId, e.UpstreamSectionId)),
            sectionId,
            upstreamSectionIds);
    }

    /// <summary>
    /// The first of <paramref name="dependencies"/> from which <paramref name="dependent"/> is reachable along
    /// <paramref name="edges"/> (dependent → dependency), so that adding the edge would make a cycle; a
    /// self-dependency always does. Null when none does.
    /// </summary>
    public static T? FindCycle<T>(IEnumerable<(T Dependent, T Dependency)> edges, T dependent, IEnumerable<T> dependencies)
        where T : struct, IEquatable<T>
    {
        var adjacency = new Dictionary<T, List<T>>();
        foreach (var (from, to) in edges)
        {
            if (!adjacency.TryGetValue(from, out var neighbors))
                adjacency[from] = neighbors = [];
            neighbors.Add(to);
        }

        foreach (var dependency in dependencies)
        {
            if (Reaches(adjacency, dependency, dependent))
                return dependency;
        }
        return null;
    }

    private static bool Reaches<T>(Dictionary<T, List<T>> adjacency, T start, T target) where T : struct, IEquatable<T>
    {
        var visited = new HashSet<T>();
        var stack = new Stack<T>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.Equals(target))
                return true;
            if (!visited.Add(current) || !adjacency.TryGetValue(current, out var neighbors))
                continue;
            foreach (var neighbor in neighbors)
            {
                if (!visited.Contains(neighbor))
                    stack.Push(neighbor);
            }
        }
        return false;
    }
}
