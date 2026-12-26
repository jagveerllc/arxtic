using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Google;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Connectors.Google;

/// <summary>
/// The fixtures written from Google's API reference (test/connector-stub/fixtures/google, CONTRACTS C41.4): the
/// connector reads each answer as published, and <see cref="FakeGoogle"/> answers with the same keys and types, as the
/// stub's tests check for the stub, so the fakes and the fixtures can't drift apart.
/// </summary>
public class GoogleFixtureTests
{
    [Fact]
    public void FilesGet_IsReadAsPublished()
    {
        var file = GoogleDriveReader.Read(Fixture("file.json"))!;

        file.Should().Be(new DriveFile("1docPolicy0123456789", "Travel policy", GoogleDriveReader.DocMime, "7", false, null));
    }

    [Fact]
    public void ValuesGet_BecomesATable()
    {
        GoogleSheetTable.Write(Fixture("values.json"), 2000, 50).Should().Be(
            "| Plan | Price | Notes |\n| --- | --- | --- |\n| Starter | $10 | Monthly |\n| Pro | $20 | Billed \"yearly\", or monthly |");
        GoogleSheetTable.Write(JsonDocument.Parse("""{"range":"A1:B2","majorDimension":"ROWS"}""").RootElement, 10, 10)
            .Should().BeEmpty("Sheets leaves out the values of an empty range");
    }

    [Fact]
    public async Task TheFakesAnswers_HaveTheFixturesShapes()
    {
        var google = new FakeGoogle();
        google.Add(new FakeDriveFile("1docPolicy0123456789", "Travel policy", GoogleDriveReader.DocMime, "7") { Content = "x" });
        var sheet = google.Add(new FakeDriveFile("1sheetPrices012345678", "Prices", GoogleDriveReader.SheetMime, "4"));
        sheet.Sheets.Add(new FakeSheet("Prices", [["Plan", "Price", "Notes"], ["Starter", "$10", "Monthly"]], 0));
        var client = new HttpClient(google.Handler);
        client.DefaultRequestHeaders.Authorization = new("Bearer", FakeGoogle.Token);
        async Task<JsonElement> Get(string url) => JsonDocument.Parse(await client.GetStringAsync(url)).RootElement;

        Shape(await Get(GoogleDriveReader.FileUrl(new GoogleOptions(), "1docPolicy0123456789"))).Should().Be(Shape(Fixture("file.json")));
        Shape(await Get($"{FakeGoogle.SheetsApi}/v4/spreadsheets/{sheet.Id}?fields=sheets.properties")).Should().Be(Shape(Fixture("spreadsheet.json")));
        Shape(await Get($"{FakeGoogle.SheetsApi}/v4/spreadsheets/{sheet.Id}/values/{Uri.EscapeDataString("'Prices'!A1:C3")}"))
            .Should().Be(Shape(Fixture("values.json")));

        var missing = await client.GetAsync($"{FakeGoogle.Api}/drive/v3/files/1missing0123456789");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        Shape(JsonDocument.Parse(await missing.Content.ReadAsStringAsync()).RootElement).Should().Be(Shape(Fixture("error-404.json")));
    }

    [Fact]
    public void EveryFixture_IsLinkedIn_AndNoneHoldsAnEmailAddressOrAKey()
    {
        var directory = Path.GetDirectoryName(FakeGoogle.FixturePath("file.json"))!;
        var names = Directory.GetFiles(directory).Select(Path.GetFileName).ToList();

        names.Should().Contain(["README.md", "files.json", "file.json", "spreadsheet.json", "values.json", "token.json",
            "about.json", "error-401.json", "error-404.json", "error-403-rate-limit.json", "sheets-error-400.json"]);
        foreach (var name in names)
        {
            var text = File.ReadAllText(Path.Combine(directory, name!));
            text.Should().NotMatchRegex(@"[\w.+-]+@[\w-]+\.[\w.]+", $"{name} holds no email address");
            text.Should().NotContain("AIza", $"{name} holds no API key");
        }
    }

    /// <summary>A JSON value's shape, as lib/shape.mjs computes it: types, keys sorted, an array by its first element.</summary>
    private static string Shape(JsonElement value) => Describe(value).ToJsonString();

    private static JsonNode Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => new JsonObject(value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Name, (JsonNode?)Describe(p.Value)))),
        JsonValueKind.Array => value.GetArrayLength() == 0 ? new JsonArray() : new JsonArray(Describe(value[0])),
        JsonValueKind.String => JsonValue.Create("string"),
        JsonValueKind.Number => JsonValue.Create("number"),
        JsonValueKind.True or JsonValueKind.False => JsonValue.Create("boolean"),
        _ => JsonValue.Create("null")
    };

    private static JsonElement Fixture(string name) => JsonDocument.Parse(File.ReadAllText(FakeGoogle.FixturePath(name))).RootElement;
}
