using System.Net;
using System.Text;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Google;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Xunit;

namespace Arxtic.Tests.Connectors.Google;

/// <summary>
/// The Google Drive connector (CONTRACTS C36.2, C36.3, C31.5) against <see cref="FakeGoogle"/>, through the real
/// <see cref="SourceChecker"/>: each file type, the change signals, the caps, whose account reads a file, and every failure.
/// </summary>
public class GoogleDriveConnectorTests
{
    private const string DocId = "1docPolicy0123456789";
    private const string SheetId = "1sheetPrices012345678";
    private const string Config = $$"""{"file":"{{DocId}}"}""";

    private readonly FakeGoogle _google = new();

    // ---- A Google Doc ----

    [Fact]
    public async Task ADoc_IsReadAsMarkdown_AndTheSameVersionIsNotModified_AndANewOneIsRead()
    {
        var doc = _google.Add(new FakeDriveFile(DocId, "Travel policy", GoogleDriveReader.DocMime, "7")
        {
            Content = "# Travel policy\n\nBook flights at least 14 days ahead."
        });
        var (check, _) = Check(Config);

        var first = await check.CheckAsync();

        first.Outcome.Should().Be(SourceCheckOutcome.Changed);
        check.Latest.Text.Should().Be("# Travel policy\n\nBook flights at least 14 days ahead.");
        check.Latest.ETag.Should().Be("drive:7");
        _google.Requests.Select(r => r.RequestUri!.PathAndQuery).Should().Equal(
            $"/drive/v3/files/{DocId}?fields=id%2Cname%2CmimeType%2Cversion%2Ctrashed%2Csize&supportsAllDrives=true",
            $"/drive/v3/files/{DocId}/export?mimeType=text%2Fmarkdown");
        _google.Requests.Should().OnlyContain(r => r.Headers.Authorization!.ToString() == $"Bearer {FakeGoogle.Token}");

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        _google.Paths.Should().HaveCount(3, "the same version: the metadata only, no export");

        doc.Edit("# Travel policy\n\nBook flights at least 21 days ahead.");
        var third = await check.CheckAsync();
        third.Outcome.Should().Be(SourceCheckOutcome.Changed);
        check.Latest.ETag.Should().Be("drive:8");
        check.Latest.DiffFromPrevious.Should().Contain("+Book flights at least 21 days ahead.");
    }

    [Fact]
    public async Task ADoc_WithoutDrivesMarkdownExport_IsReadAsPlainText()
    {
        _google.Add(new FakeDriveFile(DocId, "Policy", GoogleDriveReader.DocMime) { Content = "# Policy\n\nText." });
        _google.Fail("mimeType=text/markdown", () => FakeGoogle.DriveError(HttpStatusCode.BadRequest, "badRequest", "Unsupported."));
        var (check, _) = Check(Config);

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);

        check.Latest.Text.Should().Be("Policy\n\nText.");
        _google.Requests.Last().RequestUri!.Query.Should().Be("?mimeType=text%2Fplain");
    }

    [Fact]
    public async Task SlidesAndTextFiles_AreReadAsText()
    {
        _google.Add(new FakeDriveFile("1slidesDeck012345678", "Kickoff", GoogleDriveReader.SlidesMime) { Content = "Kickoff\n\nGoals" });
        _google.Add(new FakeDriveFile("1textNotes0123456789", "notes.md", "text/markdown") { Content = "- Standup at 9:30" });
        _google.Add(new FakeDriveFile("1jsonData0123456789", "data.json", "application/json") { Content = """{"price":10}""" });

        var (slides, _) = Check("""{"file":"1slidesDeck012345678"}""");
        (await slides.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        slides.Latest.Text.Should().Be("Kickoff\n\nGoals");

        var (text, _) = Check("""{"file":"1textNotes0123456789"}""");
        (await text.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        text.Latest.Text.Should().Be("- Standup at 9:30");
        _google.Requests.Last().RequestUri!.Query.Should().Be("?alt=media&supportsAllDrives=true");

        var (json, _) = Check("""{"file":"1jsonData0123456789"}""");
        (await json.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        json.Latest.Text.Should().Be("""{"price":10}""");
    }

    [Fact]
    public async Task ALargeTextFile_IsAskedForByRange_AndCutWithAMarker()
    {
        var big = string.Concat(Enumerable.Repeat("0123456789abcdé\n", 110_000)); // about 1.8 MB
        _google.Add(new FakeDriveFile("1textLarge0123456789", "big.txt", "text/plain") { Content = big });
        var (connector, source) = Direct("""{"file":"1textLarge0123456789"}""");

        var fetch = await connector.FetchAsync(source, null, default);

        _google.Requests.Last().Headers.Range!.ToString().Should().Be($"bytes=0-{GoogleDriveReader.MaxFileTextBytes - 1}");
        fetch.Text.Should().EndWith(GoogleDriveReader.Marker(GoogleDriveReader.MaxFileTextBytes));
        Encoding.UTF8.GetByteCount(fetch.Text).Should().BeLessThan(GoogleDriveReader.MaxFileTextBytes + 200);
        fetch.Text.Should().NotContain("�", "no character is cut in half");
    }

    [Fact]
    public async Task APdf_GoesThroughTheDocumentParser_AndOneOver10MB_FailsBeforeItIsDownloaded()
    {
        _google.Add(new FakeDriveFile("1pdfReport0123456789", "report.pdf", "application/pdf") { Binary = Encoding.UTF8.GetBytes("Quarterly report") });
        _google.Add(new FakeDriveFile("1pdfHuge01234567890", "huge.pdf", "application/pdf") { Binary = [1], ReportedSize = 11 * 1024 * 1024 });
        var parser = new FakeDocumentParser();

        var (pdf, _) = Check("""{"file":"1pdfReport0123456789"}""", parser: parser);
        (await pdf.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        pdf.Latest.Text.Should().Be("Parsed: Quarterly report");
        parser.Parsed.Should().ContainSingle().Which.Should().Be(("file.pdf", "application/pdf", 16));

        var (huge, _) = Check("""{"file":"1pdfHuge01234567890"}""", parser: parser);
        var result = await huge.CheckAsync();
        result.Error.Should().Be("The PDF is larger than 10 MB, the most Arxtic reads.");
        _google.Requests.Should().NotContain(r => r.RequestUri!.Query.Contains("alt=media") && r.RequestUri.AbsolutePath.Contains("1pdfHuge"));
    }

    [Theory]
    [InlineData("image/png", "Arxtic can't read this file type from Drive.")]
    [InlineData("application/vnd.google-apps.form", "Arxtic can't read this file type from Drive.")]
    [InlineData("application/vnd.google-apps.folder", "Arxtic can't read this file type from Drive.")]
    public async Task AFileArxticCantRead_FailsSayingSo(string mimeType, string error)
    {
        _google.Add(new FakeDriveFile("1otherFile0123456789", "other", mimeType) { Binary = [1, 2, 3] });
        var (check, _) = Check("""{"file":"1otherFile0123456789"}""");

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be(error);
        _google.Paths.Should().ContainSingle("only the metadata is read");
    }

    // ---- A Google Sheet ----

    [Fact]
    public async Task ASheet_IsReadAsATable_ItsFirstSheet_WithinTheCaps()
    {
        AddSheet();
        var (check, _) = Check($$"""{"file":"{{SheetId}}"}""");

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);

        check.Latest.Text.Should().Be("| Plan | Price | Notes |\n| --- | --- | --- |\n| Starter | $10 | Monthly |\n| Pro | $20 | Billed \"yearly\", or monthly |");
        var requests = _google.Requests.Select(r => Uri.UnescapeDataString(r.RequestUri!.PathAndQuery)).ToList();
        requests[1].Should().Be($"/v4/spreadsheets/{SheetId}?fields=sheets.properties");
        requests[2].Should().Be($"/v4/spreadsheets/{SheetId}/values/'Prices'!A1:AY2001?majorDimension=ROWS&valueRenderOption=FORMATTED_VALUE",
            "2,000 rows and 50 columns, and one more of each to tell that there's more");
        _google.Requests[1].RequestUri!.Host.Should().Be("sheets.googleapis.com");
        check.Latest.ETag.Should().Be("drive:1");
    }

    [Fact]
    public async Task ANamedSheetAndARange_AreReadAsGiven_WithoutListingTheSheets()
    {
        AddSheet();
        var (check, _) = Check($$"""{"file":"{{SheetId}}","sheet":"Plans, 2027","range":"a1:b5"}""");

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);

        check.Latest.Text.Should().Be("| Plan | Price |\n| --- | --- |\n| Starter | $12 |");
        _google.Requests.Select(r => Uri.UnescapeDataString(r.RequestUri!.AbsolutePath)).Should().Equal(
            $"/drive/v3/files/{SheetId}", $"/v4/spreadsheets/{SheetId}/values/'Plans, 2027'!A1:B5");
    }

    [Fact]
    public async Task RowsAndColumnsPastTheCaps_AreCutWithAMarker()
    {
        var sheet = _google.Add(new FakeDriveFile(SheetId, "Big", GoogleDriveReader.SheetMime));
        sheet.Sheets.Add(new FakeSheet("Data", Enumerable.Range(1, 6).Select(r => Enumerable.Range(1, 5).Select(c => $"r{r}c{c}").ToArray()).ToArray()));
        var options = FakeGoogle.Configured();
        options.MaxSheetRows = 3;
        options.MaxSheetColumns = 2;
        var (check, _) = Check($$"""{"file":"{{SheetId}}","range":"B2:Z"}""", options);

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);

        Uri.UnescapeDataString(_google.Requests.Last().RequestUri!.AbsolutePath).Should().EndWith("/values/'Data'!B2:D5");
        check.Latest.Text.Should().Be("| r2c2 | r2c3 |\n| --- | --- |\n| r3c2 | r3c3 |\n| r4c2 | r4c3 |\n\n[... cut at 3 rows and 2 columns: the sheet has more ...]");
    }

    [Fact]
    public async Task AnUnknownSheet_FailsWithoutGooglesText()
    {
        AddSheet();
        var (check, _) = Check($$"""{"file":"{{SheetId}}","sheet":"Missing"}""");

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be("Google Sheets can't read that sheet or range.");
    }

    // ---- The files people picked ----

    [Fact]
    public async Task AFile_IsReadWithTheAccountItWasPickedWith_AndOneThatWorksComesFirst()
    {
        _google.Add(new FakeDriveFile(DocId, "Policy", GoogleDriveReader.DocMime) { Content = "Text" });
        _google.ValidTokens.Clear();
        _google.ValidTokens.Add("ya29.bo");
        var check = new ConnectorCheck(_google.Connector(new CredentialAccess(_google.Accounts, _google.Accounts)), ConnectorType.GoogleDrive, Config);
        var project = check.Source.ProjectId;
        _google.Pick(project, "ada", DocId).RefusedAt = DateTimeOffset.UtcNow;
        _google.Pick(project, "cy", "1anotherFile012345678");
        var bo = _google.Pick(project, "bo", DocId);
        _google.Accounts.Connected[bo.Id] = _google.Accounts.Connected[bo.Id] with { Tokens = new OAuthTokens("ya29.bo", "refresh-bo") };

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);

        _google.Requests.Should().OnlyContain(r => r.Headers.Authorization!.Parameter == "ya29.bo");
    }

    [Fact]
    public async Task AFileNobodyPickedForThisProject_IsNeverAskedFor()
    {
        _google.Add(new FakeDriveFile(DocId, "Policy", GoogleDriveReader.DocMime) { Content = "Text" });
        var check = new ConnectorCheck(_google.Connector(new FakeCredentialAccess()), ConnectorType.GoogleDrive, Config);
        _google.Pick(Guid.NewGuid());
        _google.Pick(check.Source.ProjectId, "google-user-1", "1anotherFile012345678");

        var result = await check.CheckAsync();

        result.Error.Should().Be("This project can't open that file. Choose it in Google Drive again.");
        _google.Requests.Should().BeEmpty();
    }

    // ---- Failures ----

    [Theory]
    [InlineData("404", "Google Drive answered 404: the file is gone, or isn't shared with this account.")]
    [InlineData("403", "Google Drive answered 403: this account can't read the file.")]
    [InlineData("500", "Google Drive answered 500.")]
    [InlineData("trashed", "The file is in Google Drive's trash.")]
    [InlineData("unshared", "Google Drive answered 404: the file is gone, or isn't shared with this account.")]
    public async Task ARefusal_FailsTheCheck_WithItsMeaning_AndNothingGoogleWrote(string kind, string error)
    {
        var doc = _google.Add(new FakeDriveFile(DocId, "Policy", GoogleDriveReader.DocMime) { Content = "Text" });
        switch (kind)
        {
            case "404":
                _google.Fail(DocId, () => FakeGoogle.Fixture(HttpStatusCode.NotFound, "error-404.json"));
                break;
            case "403":
                _google.Fail(DocId, () => FakeGoogle.DriveError(HttpStatusCode.Forbidden, "insufficientFilePermissions", "secret-detail"));
                break;
            case "500":
                _google.Fail(DocId, () => FakeGoogle.Json(HttpStatusCode.InternalServerError, "<html>secret-detail</html>"));
                break;
            case "trashed":
                doc.Trashed = true;
                break;
            case "unshared":
                doc.Access = "none";
                break;
        }
        var (check, _) = Check(Config);

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be(error);
        check.Source.HealthStatus.Should().Be(HealthStatus.Unhealthy);
        check.Snapshots.Snapshots.Should().ContainSingle().Which.Error.Should().NotContain("secret-detail").And.NotContain("File not found");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARateLimit_IsABusyCheck_WithGooglesDelay(bool as403)
    {
        _google.Add(new FakeDriveFile(DocId, "Policy", GoogleDriveReader.DocMime) { Content = "Text" });
        _google.Fail(DocId, () =>
        {
            if (!as403)
                return FakeGoogle.RateLimited(120);
            var answer = FakeGoogle.Fixture(HttpStatusCode.Forbidden, "error-403-rate-limit.json");
            answer.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return answer;
        });
        var (check, _) = Check(Config);

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Busy);
        result.RetryAfter.Should().Be(TimeSpan.FromSeconds(120));
        result.Error.Should().Be("Google is rate-limiting requests; the check will be retried.");
        check.Snapshots.Snapshots.Should().BeEmpty("a busy check records nothing");
    }

    [Fact]
    public async Task A401_AsksThePlatformToRefresh_AndTriesOnceMore_WithTheNewToken()
    {
        _google.Add(new FakeDriveFile(DocId, "Policy", GoogleDriveReader.DocMime) { Content = "Text" });
        _google.ValidTokens.Clear();
        _google.ValidTokens.Add("ya29.refreshed");
        var (check, credentials) = Check(Config);
        credentials.Renewed = "ya29.refreshed";

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);

        credentials.Refused.Should().ContainSingle();
        _google.Requests.Select(r => r.Headers.Authorization!.Parameter).Should().Equal(FakeGoogle.Token, "ya29.refreshed", "ya29.refreshed");
    }

    [Fact]
    public async Task ARefusedRefresh_FailsTheCheck_SayingToReconnect()
    {
        _google.Add(new FakeDriveFile(DocId, "Policy", GoogleDriveReader.DocMime) { Content = "Text" });
        _google.ValidTokens.Clear();
        var (check, credentials) = Check(Config);

        var result = await check.CheckAsync();

        result.Error.Should().Be("GoogleDrive account isn't connected any more. Connect it again.");
        credentials.Refused.Should().ContainSingle();
        _google.Requests.Should().ContainSingle("nothing more once the platform says it needs reconnecting");
    }

    [Fact]
    public async Task ARefreshThatGoogleRefusesToo_FailsTheCheck()
    {
        _google.Add(new FakeDriveFile(DocId, "Policy", GoogleDriveReader.DocMime) { Content = "Text" });
        _google.ValidTokens.Clear();
        var (check, credentials) = Check(Config);
        credentials.Renewed = "ya29.also-refused";

        var result = await check.CheckAsync();

        result.Error.Should().Be("GoogleDrive account isn't connected any more. Connect it again.");
        _google.Requests.Should().HaveCount(2);
    }

    // ---- Settings and the catalog ----

    [Theory]
    [InlineData("""{"file":"1docPolicy0123456789"}""", null)]
    [InlineData("""{"file":"1sheetPrices012345678","name":"Prices","sheet":"Prices","range":"A1:F200"}""", null)]
    [InlineData("""{"file":"1docPolicy0123456789","range":"2:500"}""", null)]
    [InlineData("""{"file":"1docPolicy0123456789","range":"A5:F"}""", null)]
    [InlineData("""{}""", GoogleDriveConfig.Usage)]
    [InlineData("""[]""", GoogleDriveConfig.Usage)]
    [InlineData("""{"file":"short"}""", "file must be the ID of a file chosen in Google Drive.")]
    [InlineData("""{"file":"https://docs.google.com/document/d/1docPolicy0123456789/edit"}""", "file must be the ID of a file chosen in Google Drive.")]
    [InlineData("""{"file":"1docPolicy0123456789","range":"A1:F2:G3"}""", "range must be an A1 range, such as A1:F200, A:F or 2:500.")]
    [InlineData("""{"file":"1docPolicy0123456789","range":"B5:A1"}""", "range must be an A1 range, such as A1:F200, A:F or 2:500.")]
    [InlineData("""{"file":"1docPolicy0123456789","range":"Sheet1!A1"}""", "range must be an A1 range, such as A1:F200, A:F or 2:500.")]
    [InlineData("""{"file":"1docPolicy0123456789","range":"5"}""", "range must be an A1 range, such as A1:F200, A:F or 2:500.")]
    [InlineData("""{"file":1}""", "file must be text.")]
    public void Settings_AreChecked_AsTheContractSays(string config, string? error)
    {
        _google.Connector(new FakeCredentialAccess()).ValidateConfig(config).Should().Be(error);
    }

    [Fact]
    public void ASheetName_IsAtMost100Characters()
    {
        var connector = _google.Connector(new FakeCredentialAccess());
        connector.ValidateConfig($$"""{"file":"1docPolicy0123456789","sheet":"{{new string('s', 100)}}"}""").Should().BeNull();
        connector.ValidateConfig($$"""{"file":"1docPolicy0123456789","sheet":"{{new string('s', 101)}}"}""")
            .Should().Be("sheet must be a sheet's name, at most 100 characters.");
    }

    [Fact]
    public void TheCatalogEntry_AsksForNoAccountFirst_AndIsThereOnlyWhenTheClientIsSet()
    {
        var configured = _google.Connector(new FakeCredentialAccess()).Describe();
        configured.Should().BeEquivalentTo(new
        {
            Type = ConnectorType.GoogleDrive, Label = "Google Drive", Group = ConnectorGroup.Docs, CredentialProvider = "google",
            Credential = CredentialNeed.Optional, CredentialKinds = Array.Empty<CredentialKind>(), HookModes = Array.Empty<HookMode>(),
            AppHook = false, ListsItems = false, DefaultInterval = CheckInterval.Daily, Available = true
        });
        configured.Fields.Select(f => f.Key).Should().Equal("file", "name", "sheet", "range");
        configured.Fields.Where(f => f.Required).Select(f => f.Key).Should().Equal("file");

        _google.Connector(new FakeCredentialAccess(), new GoogleOptions { ClientId = "", ClientSecret = "" }).Describe().Available.Should().BeFalse();
    }

    // ---- Helpers ----

    private (ConnectorCheck Check, FakeCredentialAccess Credentials) Check(
        string config, GoogleOptions? options = null, IDocumentParser? parser = null)
    {
        var credentials = new FakeCredentialAccess();
        var check = new ConnectorCheck(_google.Connector(credentials, options, parser), ConnectorType.GoogleDrive, config);
        credentials.With(check.Source.ProjectId, ConnectorType.GoogleDrive, FakeGoogle.Token, CredentialKind.OAuth);
        _google.Pick(check.Source.ProjectId);
        return (check, credentials);
    }

    private (GoogleDriveConnector Connector, Source Source) Direct(string config)
    {
        var projectId = Guid.NewGuid();
        _google.Pick(projectId);
        return (_google.Connector(FakeGoogle.Credentials(projectId)), new Source(projectId, ConnectorType.GoogleDrive, "Drive", config));
    }

    private void AddSheet()
    {
        var sheet = _google.Add(new FakeDriveFile(SheetId, "Prices", GoogleDriveReader.SheetMime));
        sheet.Sheets.Add(new FakeSheet("Prices", [["Plan", "Price", "Notes"], ["Starter", "$10", "Monthly"], ["Pro", "$20", "Billed \"yearly\", or monthly"]], 0));
        sheet.Sheets.Add(new FakeSheet("Plans, 2027", [["Plan", "Price"], ["Starter", "$12"]], 1734023452));
    }
}
