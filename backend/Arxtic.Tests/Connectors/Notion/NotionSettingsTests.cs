using System.Text.Json.Nodes;
using Arxtic.Infrastructure.Connectors.Notion;
using FluentAssertions;
using Arxtic.Tests.Fakes;
using Xunit;

namespace Arxtic.Tests.Connectors.Notion;

/// <summary>A Notion source's settings (CONTRACTS C37.2), its IDs, and the request pace (C37.3).</summary>
public class NotionSettingsTests
{
    private const string Id = "59833787-2cf9-4fdf-8782-e53db20768a5";

    [Theory]
    [InlineData("598337872cf94fdf8782e53db20768a5")]
    [InlineData("59833787-2cf9-4fdf-8782-e53db20768a5")]
    [InlineData("598337872CF94FDF8782E53DB20768A5")]
    [InlineData("https://www.notion.so/acme/Release-plan-598337872cf94fdf8782e53db20768a5")]
    [InlineData("https://www.notion.so/598337872cf94fdf8782e53db20768a5?pvs=4")]
    [InlineData("https://acme.notion.site/Release-plan-598337872cf94fdf8782e53db20768a5#heading")]
    [InlineData("https://www.notion.so/acme/598337872cf94fdf8782e53db20768a5?v=0123456789abcdef0123456789abcdef")]
    [InlineData("https://www.notion.so/acme/Tracker-0123456789abcdef0123456789abcdef?p=598337872cf94fdf8782e53db20768a5&pm=s")]
    [InlineData("  598337872cf94fdf8782e53db20768a5  ")]
    public void AnId_IsReadFromAUrlsPath_OrAPeek_NeverTheView(string reference)
    {
        NotionSettings.ParseId(reference).Should().Be(Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not an id")]
    [InlineData("598337872cf94fdf8782e53db20768a")]
    [InlineData("598337872cf94fdf8782e53db20768a5a")]
    [InlineData("5983-37872cf94fdf8782e53db20768a5")]
    [InlineData("https://www.notion.so/acme/Release-plan")]
    [InlineData("javascript:598337872cf94fdf8782e53db20768a5")]
    public void AnythingElse_IsNoId(string reference)
    {
        NotionSettings.ParseId(reference).Should().BeNull();
    }

    [Fact]
    public void APage_AndADatabaseWithItsQuery_Parse()
    {
        NotionSettings.Parse($$"""{"page":"{{Id}}"}""").Settings.Should().BeEquivalentTo(
            new { Mode = NotionMode.Page, Id, Filter = (JsonObject?)null, MaxItems = NotionSettings.DefaultMaxItems });

        var (database, error) = NotionSettings.Parse(
            $$$"""{"mode":"database","database":"{{{Id}}}","filter":{"property":"Done","checkbox":{"equals":true}},"sorts":[{"timestamp":"created_time","direction":"ascending"}],"maxItems":100}""");
        error.Should().BeNull();
        database!.Mode.Should().Be(NotionMode.Database);
        database.Filter!.ToJsonString().Should().Be("""{"property":"Done","checkbox":{"equals":true}}""");
        database.Sorts!.ToJsonString().Should().Be("""[{"timestamp":"created_time","direction":"ascending"}]""");
        database.MaxItems.Should().Be(100);
    }

    [Theory]
    [InlineData(null, "Give a Notion page or database.")]
    [InlineData("[]", "Notion settings are a JSON object.")]
    [InlineData("{", "Notion settings aren't valid JSON.")]
    [InlineData("{}", "Give either a Notion page or a database, not both.")]
    [InlineData($$"""{"page":"{{Id}}","database":"{{Id}}"}""", "Give either a Notion page or a database, not both.")]
    [InlineData($$"""{"page":"{{Id}}","token":"secret"}""", "Notion settings have no \"token\" setting.")]
    [InlineData("""{"page":42}""", "page is text: a Notion URL or ID.")]
    [InlineData("""{"page":"nope"}""", "page is a Notion page's URL or its ID (32 hexadecimal characters).")]
    [InlineData("""{"database":"nope"}""", "database is a Notion database's URL or its ID (32 hexadecimal characters).")]
    [InlineData($$"""{"mode":"database","page":"{{Id}}"}""", "Give the Notion database to read.")]
    [InlineData($$"""{"mode":"page","database":"{{Id}}"}""", "Give the Notion page to read.")]
    [InlineData($$"""{"mode":"table","page":"{{Id}}"}""", "mode is page or database.")]
    [InlineData($$"""{"page":"{{Id}}","maxItems":5}""", "maxItems applies only to a database.")]
    [InlineData($$"""{"database":"{{Id}}","filter":[]}""", "filter is a Notion filter object.")]
    [InlineData($$$"""{"database":"{{{Id}}}","sorts":{}}""", "sorts is a list of Notion sorts.")]
    [InlineData($$"""{"database":"{{Id}}","maxItems":0}""", "maxItems is a whole number from 1 to 100.")]
    [InlineData($$"""{"database":"{{Id}}","maxItems":101}""", "maxItems is a whole number from 1 to 100.")]
    [InlineData($$"""{"database":"{{Id}}","maxItems":"5"}""", "maxItems is a whole number from 1 to 100.")]
    [InlineData($$"""{"database":"{{Id}}","maxItems":2.5}""", "maxItems is a whole number from 1 to 100.")]
    public void BadSettings_SayWhatsWrong(string? config, string error)
    {
        NotionSettings.Parse(config).Should().Be(((NotionSettings?)null, error));
    }

    [Fact]
    public void TheFilter_IsCheckedOnlyForSizeAndDepth()
    {
        static JsonNode Nest(int levels) => levels == 1 ? new JsonObject() : new JsonObject { ["and"] = Nest(levels - 1) };
        var tooLarge = new JsonObject { ["property"] = new string('x', NotionSettings.MaxFilterBytes) };

        NotionSettings.Parse(new JsonObject { ["database"] = Id, ["filter"] = Nest(10) }.ToJsonString()).Error.Should().BeNull();
        NotionSettings.Parse(new JsonObject { ["database"] = Id, ["filter"] = Nest(11) }.ToJsonString()).Error
            .Should().Be("filter is at most 10 levels deep.");
        NotionSettings.Parse(new JsonObject { ["database"] = Id, ["sorts"] = new JsonArray(Nest(10)) }.ToJsonString()).Error
            .Should().Be("sorts is at most 10 levels deep.");
        NotionSettings.Parse(new JsonObject { ["database"] = Id, ["filter"] = tooLarge }.ToJsonString()).Error
            .Should().Be("filter is at most 8 KiB.");
        NotionSettings.Parse(new JsonObject { ["database"] = Id, ["filter"] = new JsonObject { ["anything"] = "Notion decides" } }.ToJsonString())
            .Error.Should().BeNull("Notion's own JSON is passed through as data");
    }

    [Fact]
    public void ThePacer_SpacesRequestsAThirdOfASecondApart_PerCredential()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
        var pacer = new NotionPacer(time);

        var waits = Enumerable.Range(0, 4).Select(_ => pacer.Reserve("credential-1")).ToList();

        waits[0].Should().Be(TimeSpan.Zero);
        waits[3].Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1), "the fourth request in a second waits for the next second");
        waits.Zip(waits.Skip(1)).Should().OnlyContain(w => w.Second - w.First == NotionPacer.Spacing);
        pacer.Reserve("credential-2").Should().Be(TimeSpan.Zero, "each credential has its own pace");

        time.Advance(TimeSpan.FromSeconds(5));
        pacer.Reserve("credential-1").Should().Be(TimeSpan.Zero, "a quiet credential starts again at once");
        pacer.WaitAsync("credential-3", default).IsCompleted.Should().BeTrue("a first request never waits");
    }
}
