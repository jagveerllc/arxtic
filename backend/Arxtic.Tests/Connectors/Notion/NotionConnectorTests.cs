using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Notion;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Xunit;

namespace Arxtic.Tests.Connectors.Notion;

/// <summary>
/// The Notion connector (CONTRACTS C37) against the fixtures: a page's blocks as Markdown within the caps, a database's
/// rows through its data source as a table and items, the validator as the change signal, and every refusal.
/// </summary>
public class NotionConnectorTests
{
    private readonly FakeNotion _notion = new();

    private (NotionConnector Connector, ConnectorCheck Check, FakeCredentialAccess Credentials) Setup(
        string config, CredentialKind kind = CredentialKind.Token, NotionOptions? options = null)
    {
        FakeCredentialAccess credentials = new();
        var connector = _notion.Connector(credentials, options);
        var check = new ConnectorCheck(connector, ConnectorType.Notion, config);
        credentials.With(check.Source.ProjectId, ConnectorType.Notion, FakeNotion.Token, kind);
        return (connector, check, credentials);
    }

    private static string Page(string id = FakeNotion.PageId) => JsonSerializer.Serialize(new { page = id });

    private static string Database(object? extra = null)
    {
        var config = new JsonObject { ["database"] = $"https://www.notion.so/acme/{FakeNotion.DatabaseId.Replace("-", "")}?v=0123456789abcdef0123456789abcdef" };
        if (extra is not null)
            foreach (var (key, value) in JsonSerializer.SerializeToNode(extra)!.AsObject())
                config[key] = value?.DeepClone();
        return config.ToJsonString();
    }

    [Fact]
    public async Task APage_IsReadAsMarkdown_EveryBlockTypeAndMark()
    {
        var (connector, check, _) = Setup(Page());

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.ContentType.Should().Be("text/markdown");
        fetch.ETag.Should().BeNull("a page's change signal is the content hash");
        fetch.Text.Should().Be("""
            # Release plan

            # Release plan

            Ship **v2** by *Friday*, see [the spec](https://example.org/spec) and run `make ship`, ~~not this~~ ([Roadmap](https://www.notion.so/3b8e1a2f7c6d4e5f9a0b1c2d3e4f5a6b), $E = mc^2$). Underlined

            ## Tasks

            - [x] Write the notes
            - [ ] Tag the release
            - Backend
              - API
            - Frontend
            1. Freeze
            2. Ship

            Details

            Hidden until opened.

            > Quality is never an accident.

            > 💡 Remember the code freeze.

            ```javascript
            console.log("shipped");
            ```

            ---

            | Owner | Area |
            | --- | --- |
            | Ada | Backend \| API |

            Page: Meeting notes

            Database: Launch tracker

            [Launch post](https://example.org/blog/launch)

            ### After the release

            $$
            a^2 + b^2 = c^2
            $$

            #### Owners
            """);
        fetch.Text.Should().NotContain("files.example.org", "files and images are left out: their URLs are signed and expire");
    }

    [Fact]
    public async Task APage_IsAlwaysRead_AndItsChildPagesAreNot()
    {
        var (connector, check, _) = Setup(Page());

        await connector.FetchAsync(check.Source, new ConnectorValidators("anything", null), default);

        _notion.Paths.Should().Equal(
            $"/v1/pages/{FakeNotion.PageId}",
            $"/v1/blocks/{FakeNotion.PageId}/children",
            "/v1/blocks/b1a2c3d4-0000-4000-8000-000000000006/children",
            "/v1/blocks/b1a2c3d4-0000-4000-8000-000000000010/children",
            "/v1/blocks/b1a2c3d4-0000-4000-8000-000000000015/children");
        _notion.Requests[1].RequestUri!.Query.Should().Be("?page_size=100");
    }

    [Fact]
    public async Task EveryRequest_CarriesThePinnedVersion_AndTheBearerToken_AndIsPacedPerCredential()
    {
        var (connector, check, _) = Setup(Page());

        await connector.FetchAsync(check.Source, null, default);

        _notion.Requests.Should().AllSatisfy(r =>
        {
            r.Headers.GetValues("Notion-Version").Should().Equal(NotionOptions.DefaultVersion);
            r.Headers.Authorization!.ToString().Should().Be($"Bearer {FakeNotion.Token}");
        });
        _notion.Pacer.Keys.Should().HaveCount(_notion.Requests.Count).And.OnlyContain(k => k == _notion.Pacer.Keys[0] && k.Length == 36 && !k.Contains(FakeNotion.Token),
            "the pace is kept per credential, never per token");
    }

    [Fact]
    public async Task ChildrenArePaged_AndReadToDepthThree_ExceptATablesRows()
    {
        var (connector, check, _) = Setup(Page());
        _notion.Blocks[FakeNotion.PageId].Clear();
        for (var i = 0; i < 150; i++)
            _notion.AddBlock(FakeNotion.PageId, "paragraph", new JsonObject { ["rich_text"] = FakeNotion.Text($"Line {i}") });
        var level1 = _notion.AddBlock(FakeNotion.PageId, "toggle", new JsonObject { ["rich_text"] = FakeNotion.Text("One") }, hasChildren: true);
        var level2 = _notion.AddBlock((string)level1["id"]!, "toggle", new JsonObject { ["rich_text"] = FakeNotion.Text("Two") }, hasChildren: true);
        var level3 = _notion.AddBlock((string)level2["id"]!, "toggle", new JsonObject { ["rich_text"] = FakeNotion.Text("Three") }, hasChildren: true);
        _notion.AddBlock((string)level3["id"]!, "paragraph", new JsonObject { ["rich_text"] = FakeNotion.Text("Four, too deep") });
        var table = _notion.AddBlock((string)level2["id"]!, "table", new JsonObject { ["table_width"] = 1 }, hasChildren: true);
        _notion.AddBlock((string)table["id"]!, "table_row", new JsonObject { ["cells"] = new JsonArray(FakeNotion.Text("A deep cell")) });

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().Contain("Line 0").And.Contain("Line 149").And.Contain("Three").And.Contain("| A deep cell |");
        fetch.Text.Should().NotContain("Four, too deep");
        _notion.Requests.Count(r => r.RequestUri!.AbsolutePath == $"/v1/blocks/{FakeNotion.PageId}/children").Should().Be(2);
        _notion.Requests[2].RequestUri!.Query.Should().Contain("start_cursor=");
    }

    [Fact]
    public async Task ALongPage_IsCutAtTheBlockCap_WithAMarker()
    {
        var (connector, check, _) = Setup(Page());
        _notion.Blocks[FakeNotion.PageId].Clear();
        for (var i = 0; i < NotionConnector.MaxBlocks + 50; i++)
            _notion.AddBlock(FakeNotion.PageId, "paragraph", new JsonObject { ["rich_text"] = FakeNotion.Text($"Line {i}") });

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().Contain($"Line {NotionConnector.MaxBlocks - 1}").And.NotContain($"Line {NotionConnector.MaxBlocks}\n");
        fetch.Text.Should().EndWith($"[Arxtic read the first {NotionConnector.MaxBlocks} blocks of this page; the rest is left out.]");
    }

    [Fact]
    public async Task APageOfManySmallBranches_IsCutAtTheCallCap()
    {
        var (connector, check, _) = Setup(Page());
        _notion.Blocks[FakeNotion.PageId].Clear();
        for (var i = 0; i < NotionConnector.MaxBlockCalls + 20; i++)
        {
            var toggle = _notion.AddBlock(FakeNotion.PageId, "toggle", new JsonObject { ["rich_text"] = FakeNotion.Text($"Toggle {i}") }, hasChildren: true);
            _notion.AddBlock((string)toggle["id"]!, "paragraph", new JsonObject { ["rich_text"] = FakeNotion.Text($"Inside {i}") });
        }

        var fetch = await connector.FetchAsync(check.Source, null, default);

        _notion.Requests.Count(r => r.RequestUri!.AbsolutePath.StartsWith("/v1/blocks/")).Should().Be(NotionConnector.MaxBlockCalls);
        fetch.Text.Should().Contain("Inside 0").And.Contain("[Arxtic read the first");
    }

    [Fact]
    public async Task ASlowNotion_CutsThePageAtItsTimeBudget_RatherThanTimingOut()
    {
        var (connector, check, _) = Setup(Page());
        _notion.Blocks[FakeNotion.PageId].Clear();
        for (var i = 0; i < 150; i++)
        {
            var toggle = _notion.AddBlock(FakeNotion.PageId, "toggle", new JsonObject { ["rich_text"] = FakeNotion.Text($"Toggle {i}") }, hasChildren: true);
            _notion.AddBlock((string)toggle["id"]!, "paragraph", new JsonObject { ["rich_text"] = FakeNotion.Text($"Inside {i}") });
        }
        _notion.PerRequest = TimeSpan.FromSeconds(1);

        var fetch = await connector.FetchAsync(check.Source, null, default);

        _notion.Requests.Should().HaveCount(1 + (int)NotionConnector.PageBudget.TotalSeconds,
            "the page, then one block call a second until the budget is spent");
        fetch.Text.Should().Contain("Inside 0").And.EndWith("blocks of this page; the rest is left out.]");
    }

    [Fact]
    public async Task Containers_ShowTheirChildren_AndUseALevelOfTheDepth()
    {
        var (connector, check, _) = Setup(Page());
        _notion.Blocks[FakeNotion.PageId].Clear();
        var columns = _notion.AddBlock(FakeNotion.PageId, "column_list", new JsonObject(), hasChildren: true);
        var left = _notion.AddBlock((string)columns["id"]!, "column", new JsonObject { ["width_ratio"] = 0.5 }, hasChildren: true);
        _notion.AddBlock((string)left["id"]!, "paragraph", new JsonObject { ["rich_text"] = FakeNotion.Text("Left column") });
        var nested = _notion.AddBlock((string)left["id"]!, "toggle", new JsonObject { ["rich_text"] = FakeNotion.Text("Nested toggle") }, hasChildren: true);
        _notion.AddBlock((string)nested["id"]!, "paragraph", new JsonObject { ["rich_text"] = FakeNotion.Text("Too deep") });
        var synced = _notion.AddBlock(FakeNotion.PageId, "synced_block", new JsonObject { ["synced_from"] = null }, hasChildren: true);
        _notion.AddBlock((string)synced["id"]!, "quote", new JsonObject { ["rich_text"] = FakeNotion.Text("Synced text") });

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().Be("# Release plan\n\nLeft column\n\nNested toggle\n\n> Synced text");
    }

    [Fact]
    public async Task APageInTheTrash_FailsTheCheck()
    {
        var (_, check, _) = Setup(Page());
        _notion.Pages[FakeNotion.PageId]["in_trash"] = true;

        var result = await check.CheckAsync();

        (result.Outcome, result.Error).Should().Be((SourceCheckOutcome.Failed, "The Notion page is in the trash."));
    }

    [Fact]
    public async Task APageNotSharedWithTheIntegration_SaysSo_WithoutNotionsText()
    {
        var (_, check, _) = Setup(Page("0123456789abcdef0123456789abcdef"));

        var result = await check.CheckAsync();

        result.Error.Should().Be("Notion answered 404: the page is gone, or isn't shared with this integration.");
        result.Error.Should().NotContain("Could not find");
    }

    [Fact]
    public async Task A403_SaysTheIntegrationCantReadIt()
    {
        var (_, check, _) = Setup(Page());
        _notion.Fail("/v1/pages/", () => FakeNotion.Json(HttpStatusCode.Forbidden,
            """{"object":"error","status":403,"code":"restricted_resource","message":"Insufficient permissions for this endpoint."}"""));

        (await check.CheckAsync()).Error.Should().Be("Notion answered 403: this integration can't read the page.");
    }

    [Fact]
    public async Task A429_PostponesTheCheck_ByRetryAfter()
    {
        var (_, check, _) = Setup(Page());
        _notion.Fail("/children", HttpStatusCode.TooManyRequests, "error-429.json", retryAfter: TimeSpan.FromSeconds(120));

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Busy);
        result.RetryAfter.Should().Be(TimeSpan.FromSeconds(120));
        check.Snapshots.Snapshots.Should().BeEmpty("a postponed check records nothing");
    }

    [Fact]
    public async Task A401_RefreshesAnOAuthTokenOnce_AndRetries()
    {
        var (connector, check, credentials) = Setup(Page(), CredentialKind.OAuth);
        _notion.ValidTokens.Clear();
        _notion.ValidTokens.Add("refreshed-token");
        credentials.Renewed = "refreshed-token";

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().StartWith("# Release plan");
        credentials.Refused.Should().ContainSingle();
    }

    [Fact]
    public async Task A401OnAPastedToken_NeedsReconnecting()
    {
        var (_, check, credentials) = Setup(Page());
        _notion.ValidTokens.Clear();

        var result = await check.CheckAsync();

        result.Error.Should().Be("Notion account isn't connected any more. Connect it again.");
        credentials.Refused.Should().ContainSingle();
    }

    [Fact]
    public async Task A401AfterARefresh_NeedsReconnecting()
    {
        var (connector, check, credentials) = Setup(Page(), CredentialKind.OAuth);
        _notion.ValidTokens.Clear();
        credentials.Renewed = "still-refused";

        var act = () => connector.FetchAsync(check.Source, null, default);

        await act.Should().ThrowAsync<ConnectAgainException>();
        credentials.Refused.Should().HaveCount(2);
    }

    [Fact]
    public async Task WithoutACredential_TheCheckSaysToConnectNotion()
    {
        FakeCredentialAccess credentials = new();
        var check = new ConnectorCheck(_notion.Connector(credentials), ConnectorType.Notion, Page());

        (await check.CheckAsync()).Error.Should().Be("Connect Notion in this project's sources.");
        _notion.Requests.Should().BeEmpty();
    }

    // ---- Databases ----

    [Fact]
    public async Task ADatabase_IsReadThroughItsDataSource_WithTheTitleAndSevenMoreProperties()
    {
        var (connector, check, _) = Setup(Database());

        var fetch = await connector.FetchAsync(check.Source, null, default);

        _notion.Paths.Should().Equal($"/v1/databases/{FakeNotion.DatabaseId}", $"/v1/data_sources/{FakeNotion.DataSourceId}",
            $"/v1/data_sources/{FakeNotion.DataSourceId}/query");
        var query = System.Web.HttpUtility.ParseQueryString(_notion.Requests[2].RequestUri!.Query).GetValues("filter_properties");
        query.Should().Equal("Name", "Done", "Due", "Estimate", "Owner", "Priority", "Spec", "Status");
        var body = JsonDocument.Parse(_notion.Bodies[2]).RootElement;
        body.GetProperty("sorts").GetRawText().Should().Be("""[{"timestamp":"last_edited_time","direction":"descending"}]""");
        body.GetProperty("page_size").GetInt32().Should().Be(NotionSettings.DefaultMaxItems);
        body.GetProperty("result_type").GetString().Should().Be("page");
        body.TryGetProperty("filter", out _).Should().BeFalse();

        fetch.Text.Should().Be("""
            # Launch tracker

            | Name | Done | Due | Estimate | Owner | Priority | Spec | Status |
            | --- | --- | --- | --- | --- | --- | --- | --- |
            | Write the launch post | No | 2026-12-15 | 3 | Ada Lovelace | High | https://example.org/spec | In progress |
            | Freeze the API | Yes |  |  |  |  |  |  |
            """);
        fetch.Text.Should().NotContain("ada@example.org", "a person's email address never leaves Notion's answer");
    }

    [Fact]
    public async Task EachRow_IsAnItem()
    {
        var (connector, check, _) = Setup(Database());

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Items.Should().HaveCount(2);
        var first = fetch.Items![0];
        first.Key.Should().Be("notion:f0e1d2c3-b4a5-4968-8776-000000000002");
        first.Title.Should().Be("Write the launch post");
        first.Url.Should().Be("https://www.notion.so/Write-the-launch-post-f0e1d2c3b4a549688776000000000002");
        first.PublishedAt.Should().Be(new DateTimeOffset(2025, 11, 10, 8, 0, 0, TimeSpan.Zero));
        first.Text.Should().Be("""
            Done: No
            Due: 2026-12-15
            Estimate: 3
            Owner: Ada Lovelace
            Priority: High
            Spec: https://example.org/spec
            Status: In progress
            """);
        fetch.Items[1].Text.Should().Be("Done: Yes");
    }

    [Fact]
    public async Task TheValidator_IsTheRowsEdits_AndTheSameOnesAreNotModified()
    {
        var (connector, check, _) = Setup(Database());

        var first = await connector.FetchAsync(check.Source, null, default);
        var again = await connector.FetchAsync(check.Source, new ConnectorValidators(first.ETag, null), default);

        first.ETag.Should().MatchRegex("^notion:[0-9a-f]{64}$");
        again.NotModified.Should().BeTrue();
        again.ETag.Should().Be(first.ETag);

        _notion.Rows[FakeNotion.DataSourceId][1]["last_edited_time"] = "2026-01-01T00:00:01.000Z";
        var edited = await connector.FetchAsync(check.Source, new ConnectorValidators(first.ETag, null), default);
        edited.NotModified.Should().BeFalse();
        edited.ETag.Should().NotBe(first.ETag);

        _notion.DataSources[FakeNotion.DataSourceId]["last_edited_time"] = "2026-01-01T00:00:02.000Z";
        var reshaped = await connector.FetchAsync(check.Source, new ConnectorValidators(edited.ETag, null), default);
        reshaped.NotModified.Should().BeFalse("a change to the columns shows even when no row changed");
    }

    [Fact]
    public async Task ANewRow_IsANewItem()
    {
        var (_, check, _) = Setup(Database());
        await check.CheckAsync();
        var row = _notion.Rows[FakeNotion.DataSourceId][0].DeepClone().AsObject();
        row["id"] = "d0d0d0d0-0000-4000-8000-000000000001";
        row["last_edited_time"] = "2026-01-01T00:00:01.000Z";
        row["properties"]!["Name"]!["title"] = FakeNotion.Text("Plan the party");
        _notion.Rows[FakeNotion.DataSourceId].Insert(0, row);

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Changed);
        result.NewItems.Should().ContainSingle().Which.Title.Should().Be("Plan the party");
    }

    [Fact]
    public async Task TheFilterSortsAndMaxItems_ArePassedThrough()
    {
        var filter = new { property = "Done", checkbox = new { equals = false } };
        var sorts = new[] { new { property = "Due", direction = "ascending" } };
        var (connector, check, _) = Setup(Database(new { mode = "database", filter, sorts, maxItems = 1 }));

        var fetch = await connector.FetchAsync(check.Source, null, default);

        var body = JsonDocument.Parse(_notion.Bodies[2]).RootElement;
        body.GetProperty("filter").GetRawText().Should().Be("""{"property":"Done","checkbox":{"equals":false}}""");
        body.GetProperty("sorts").GetRawText().Should().Be("""[{"property":"Due","direction":"ascending"}]""");
        body.GetProperty("page_size").GetInt32().Should().Be(1);
        fetch.Items.Should().ContainSingle();
    }

    [Fact]
    public async Task ARefusedFilter_SaysToCheckIt()
    {
        var (_, check, _) = Setup(Database(new { filter = new { property = "Nope" } }));
        _notion.Fail("/query", HttpStatusCode.BadRequest, "error-400-validation.json");

        (await check.CheckAsync()).Error.Should().Be("Notion refused the database query (validation_error): check the filter and sorts.");
    }

    [Fact]
    public async Task ADataSourcesOwnId_IsReadDirectly()
    {
        var (connector, check, _) = Setup(JsonSerializer.Serialize(new { database = FakeNotion.DataSourceId }));

        var fetch = await connector.FetchAsync(check.Source, null, default);

        _notion.Paths.Should().Equal($"/v1/databases/{FakeNotion.DataSourceId}", $"/v1/data_sources/{FakeNotion.DataSourceId}",
            $"/v1/data_sources/{FakeNotion.DataSourceId}/query");
        fetch.Text.Should().StartWith("# Launch tracker\n\n| Name |");
    }

    [Fact]
    public async Task AnUnknownDatabase_SaysItsGoneOrNotShared()
    {
        var (_, check, _) = Setup(JsonSerializer.Serialize(new { database = "0123456789abcdef0123456789abcdef" }));

        (await check.CheckAsync()).Error.Should().Be("Notion answered 404: the database is gone, or isn't shared with this integration.");
    }

    [Fact]
    public async Task ADatabaseWithoutADataSource_OrInTheTrash_FailsTheCheck()
    {
        var (_, check, _) = Setup(Database());
        _notion.Databases[FakeNotion.DatabaseId]["data_sources"] = new JsonArray();
        (await check.CheckAsync()).Error.Should().Be("The Notion database has no data source this integration can read.");

        _notion.Databases[FakeNotion.DatabaseId]["in_trash"] = true;
        (await check.CheckAsync()).Error.Should().Be("The Notion database is in the trash.");
    }

    [Fact]
    public async Task AnEmptyDatabase_SaysSo()
    {
        var (connector, check, _) = Setup(Database());
        _notion.Rows[FakeNotion.DataSourceId].Clear();

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().Be("# Launch tracker\n\nNo rows in this Notion database match these settings.");
        fetch.Items.Should().BeEmpty();
    }

    // ---- Catalog, settings, health ----

    [Fact]
    public void TheCatalogEntry_OffersTokens_AndOAuthOnlyWhenItsClientIsSet()
    {
        FakeCredentialAccess credentials = new();
        var tokensOnly = _notion.Connector(credentials).Describe();
        var withOAuth = _notion.Connector(credentials, new NotionOptions { ClientId = "client", ClientSecret = "secret" }).Describe();

        tokensOnly.Should().BeEquivalentTo(new
        {
            Type = ConnectorType.Notion, Label = "Notion", Group = ConnectorGroup.Docs, CredentialProvider = "notion",
            Credential = CredentialNeed.Required, CredentialKinds = new[] { CredentialKind.Token }, HookModes = Array.Empty<HookMode>(),
            AppHook = false, ListsItems = true, DefaultInterval = CheckInterval.Hourly, Available = true
        });
        tokensOnly.Fields.Select(f => (f.Key, f.ShowWhen)).Should().Equal(
            ("mode", null), ("page", "mode=page"), ("database", "mode=database"), ("filter", "mode=database"), ("sorts", "mode=database"),
            ("maxItems", "mode=database"));
        tokensOnly.Fields[0].Options.Should().Equal("page", "database");
        withOAuth.CredentialKinds.Should().Equal(CredentialKind.Token, CredentialKind.OAuth);
    }

    [Fact]
    public void TheSettingsHoldNoDestination()
    {
        _notion.Connector(new FakeCredentialAccess()).Destination(Page()).Should().BeNull();
    }
}
