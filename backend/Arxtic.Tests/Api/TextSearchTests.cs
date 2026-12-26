using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using Arxtic.Application.Archives;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Api;

/// <summary>Documents, sources and the model's answers are untrusted: no regular expression may take long on a crafted text.</summary>
public sealed class TextSearchTests
{
    private const int Length = 20_000;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);

    private static readonly string[] Starts = ["", "```", "~~~", "<!--", "[a](", "|", "http:"];

    private static readonly string[] Repeated =
        ["\n", " ", "a", "a ", "a.", "a-", "a@", "0", "[", "](", "[a](b ", "(", "<", "`", "~~", "~a", "|", "|-", "> ", "- ", "\"", "*", "_", "//", "www."];

    [Fact]
    public void EveryRegularExpression_ReadsCraftedTextInTime()
    {
        Assembly[] assemblies = [typeof(Program).Assembly, typeof(ArchiveZip).Assembly, typeof(GitHubConnector).Assembly, typeof(Source).Assembly];
        var searches = assemblies.SelectMany(a => a.GetTypes()).Where(t => !t.ContainsGenericParameters).SelectMany(Searches).ToList();
        searches.Count.Should().BeGreaterThan(50);

        var slow = searches.AsParallel().SelectMany(search =>
            from start in Starts
            from repeated in Repeated
            let time = Time(search.Regex, start + string.Concat(Enumerable.Repeat(repeated, Length / repeated.Length)) + "!")
            where time > Limit
            select $"{search.Name}: {time.TotalSeconds:0.0} s for '{start}' and many '{repeated}'").ToList();

        slow.Should().BeEmpty();
    }

    private static IEnumerable<(string Name, Regex Regex)> Searches(Type type)
    {
        const BindingFlags all = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var method in type.GetMethods(all).Where(m => m.ReturnType == typeof(Regex) && m.GetParameters().Length == 0))
            yield return ($"{type.Name}.{method.Name}", (Regex)method.Invoke(null, null)!);
        foreach (var field in type.GetFields(all).Where(f => f.FieldType == typeof(Regex) && f.GetValue(null) is not null))
            yield return ($"{type.Name}.{field.Name}", (Regex)field.GetValue(null)!);
    }

    private static TimeSpan Time(Regex search, string text)
    {
        var watch = Stopwatch.StartNew();
        for (var match = search.Match(text); match.Success && watch.Elapsed < Limit; match = match.NextMatch()) { }
        return watch.Elapsed;
    }
}
