using System.Text.RegularExpressions;
using Jagveer.Platform.Contracts.Problems;
using Xunit;

namespace Arxtic.Tests.Api;

/// <summary>Every problem <c>type</c> a <c>ProblemException</c> carries is in the table of docs/workspaces.md.</summary>
public sealed partial class ProblemTypeTests
{
    [Fact]
    public void EveryProblemTypeIsDocumented()
    {
        var root = RepositoryRoot();
        var types = Directory.EnumerateFiles(Path.Combine(root, "backend"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !file.Contains("Arxtic.Tests"))
            .SelectMany(file => Base().Matches(File.ReadAllText(file)))
            // The code is the first argument, before the title (which starts with a capital).
            .SelectMany(match => Code().Matches(match.Groups["code"].Value).Select(code => code.Groups[1].Value))
            .Distinct().Order().ToList();
        Assert.True(types.Count > 20, $"Only found {string.Join(", ", types)}");

        var docs = File.ReadAllText(Path.Combine(root, "docs", "workspaces.md"));
        Assert.All(types, type => Assert.Contains($"`{type}`", docs, StringComparison.Ordinal));
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "docs", "workspaces.md")))
                return dir.FullName;
        throw new InvalidOperationException("docs/workspaces.md not found above the test output.");
    }

    [GeneratedRegex("""ProblemException\((?<code>[^,]*),""")]
    private static partial Regex Base();

    [GeneratedRegex("\"([a-z]+(?:-[a-z]+)+)\"")]
    private static partial Regex Code();
}
