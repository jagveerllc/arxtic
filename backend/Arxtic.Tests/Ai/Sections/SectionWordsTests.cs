using System.Text.Json;
using Arxtic.Application.Ai.Sections;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Ai.Sections;

/// <summary>
/// The API splits words exactly as doc-core's <c>textWords</c> does (CONTRACTS C8 <c>LargeDeletion</c>), so its fallback
/// deletion count and the patch check agree with the collab service's <c>large-deletion</c>. Both read
/// packages/doc-core/test/fixtures/words.json.
/// </summary>
public class SectionWordsTests
{
    public static TheoryData<string, string[]> Cases()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Ai", "Fixtures", "words.json")));
        var cases = new TheoryData<string, string[]>();
        foreach (var item in file.RootElement.GetProperty("cases").EnumerateArray())
            cases.Add(item.GetProperty("text").GetString()!, item.GetProperty("words").EnumerateArray().Select(w => w.GetString()!).ToArray());
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Words_SplitAsDocCoreSplitsThem(string text, string[] words) =>
        SectionWords.Of(text).Should().Equal(words);
}
