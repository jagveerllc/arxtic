using System.Net;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Atlassian;
using Arxtic.Infrastructure.Connectors.Jira;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arxtic.Tests.Connectors.Jira;

/// <summary>
/// The Jira connector (CONTRACTS C39.1) against the stub's fixtures: Cloud's enhanced search and Data Center's search,
/// the table and the items, the validator as the change signal, each refusal Jira can answer, and the site checked
/// against the outbound rules at every check.
/// </summary>
public class JiraConnectorTests
{
    private const string CloudSite = "https://your-team.atlassian.net";
    private const string Config = """{"jql":"project = ENG ORDER BY updated DESC"}""";
    private static readonly string CloudMetadata = $$"""{"site":"{{CloudSite}}","flavor":"cloud","email":"mia@example.org"}""";
    private const string DataCenterMetadata = """{"site":"https://jira.example.org/jira","flavor":"datacenter"}""";

    private readonly FakeCredentialAccess _credentials = new();

    private (JiraConnector Connector, ConnectorCheck Check, FakeHttpMessageHandler Handler) Setup(
        Func<HttpRequestMessage, HttpResponseMessage> respond, string metadata = "", string config = Config,
        string? allowedHost = null, string token = "api-token-1")
    {
        var handler = IssueFixtures.Handler(respond);
        string[] allowed = allowedHost is null ? [] : [allowedHost];
        var connector = new JiraConnector(new AtlassianApi(TestOutbound.On(handler, allowed), TestOutbound.Allow(allowed), _credentials),
            NullLogger<JiraConnector>.Instance);
        var check = new ConnectorCheck(connector, ConnectorType.Jira, config);
        _credentials.With(check.Source.ProjectId, ConnectorType.Jira, token, metadata: metadata.Length == 0 ? CloudMetadata : metadata);
        return (connector, check, handler);
    }

    private static HttpResponseMessage Cloud(HttpRequestMessage _) => IssueFixtures.Answer(IssueFixtures.Read("jira", "search-jql.json"));

    [Fact]
    public async Task Cloud_PostsTheEnhancedSearch_WithBasicEmailAndToken()
    {
        var (connector, check, handler) = Setup(Cloud, config: """{"jql":"project = ENG","maxItems":20,"fields":["labels","summary"]}""");

        await connector.FetchAsync(check.Source, null, default);

        var request = handler.Requests.Should().ContainSingle().Subject;
        (request.Method, request.RequestUri!.ToString()).Should().Be((HttpMethod.Post, $"{CloudSite}/rest/api/3/search/jql"));
        request.Headers.Authorization!.Scheme.Should().Be("Basic");
        Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)).Should().Be("mia@example.org:api-token-1");
        request.Headers.Accept.ToString().Should().Be("application/json");
        var body = JsonDocument.Parse(handler.RequestBodies[0]).RootElement;
        body.GetProperty("jql").GetString().Should().Be("project = ENG");
        body.GetProperty("maxResults").GetInt32().Should().Be(20);
        body.GetProperty("fields").EnumerateArray().Select(f => f.GetString()).Should()
            .Equal("summary", "status", "assignee", "priority", "updated", "created", "description", "labels");
        body.TryGetProperty("startAt", out _).Should().BeFalse("the enhanced search pages by token");
    }

    [Fact]
    public async Task Cloud_TheTextIsATable_AndEachIssueAnItem()
    {
        var (connector, check, _) = Setup(Cloud);

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.ContentType.Should().Be("text/markdown");
        fetch.Text.Should().Be("""
            | Key | Summary | Status | Assignee | Updated |
            |---|---|---|---|---|
            | ENG-3 | Export the sprint report as CSV | In Progress | Mia Krystof | 2025-12-05 10:00 |
            | ENG-2 | Sprint board loads slowly | To Do | Unassigned | 2025-12-04 16:45 |
            | ENG-1 | Set up the sprint board | Done | Ada Lovelace | 2025-12-03 12:00 |

            """.ReplaceLineEndings("\n"));
        fetch.Items!.Select(i => i.Key).Should().Equal("jira:ENG-3", "jira:ENG-2", "jira:ENG-1");
        var first = fetch.Items![0];
        first.Title.Should().Be("ENG-3 Export the sprint report as CSV");
        first.Url.Should().Be($"{CloudSite}/browse/ENG-3");
        first.PublishedAt.Should().Be(new DateTimeOffset(2025, 12, 2, 9, 30, 0, TimeSpan.Zero));
        first.Text.Should().Be("""
            Status: In Progress
            Assignee: Mia Krystof
            Priority: High

            Customers want the sprint report in a spreadsheet.

            - One row per issue
            - Story points as a number
            """.ReplaceLineEndings("\n"));
        fetch.Items[1].Text.Should().Be("Status: To Do\nAssignee: Unassigned\nPriority: Medium");
        fetch.Items[2].Text.Should().EndWith("## Columns\n\nTo Do, In Progress and Done, as @Mia Krystof asked.");
        fetch.ETag.Should().MatchRegex("^jira:[0-9a-f]{64}$");
    }

    [Fact]
    public async Task ExtraFields_AreAColumn_AndALineOfEachItem()
    {
        var (connector, check, _) = Setup(Cloud, config: """{"jql":"project = ENG","fields":["summary","labels"]}""");

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Split('\n')[0].Should().Be("| Key | Summary | Status | Assignee | Updated | labels |");
        fetch.Text.Should().Contain("| ENG-3 | Export the sprint report as CSV | In Progress | Mia Krystof | 2025-12-05 10:00 | customer, reporting |");
        fetch.Items![0].Text.Should().Contain("Priority: High\nlabels: customer, reporting\n");
        fetch.Items[1].Text.Should().NotContain("labels", "an empty list shows nothing");
    }

    [Fact]
    public async Task DataCenter_PostsTheApi2Search_WithTheBearerToken_AndReadsTheDescriptionAsText()
    {
        var (connector, check, handler) = Setup(_ => IssueFixtures.Answer(IssueFixtures.Read("jira", "search-datacenter.json")),
            DataCenterMetadata, token: "pat-1");

        var fetch = await connector.FetchAsync(check.Source, null, default);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.RequestUri!.ToString().Should().Be("https://jira.example.org/jira/rest/api/2/search");
        request.Headers.Authorization!.ToString().Should().Be("Bearer pat-1");
        var body = JsonDocument.Parse(handler.RequestBodies[0]).RootElement;
        (body.GetProperty("startAt").GetInt32(), body.GetProperty("maxResults").GetInt32()).Should().Be((0, 50));
        fetch.Items![0].Url.Should().Be("https://jira.example.org/jira/browse/ENG-3");
        fetch.Items[0].Text.Should().EndWith("Customers want the sprint report in a *spreadsheet*.\n\n* One row per issue\n* Story points as a number");
        fetch.Text.Should().Contain("| ENG-2 | Sprint board loads slowly | To Do | Unassigned | 2025-12-04 16:45 |");
    }

    [Fact]
    public async Task TheSameIssues_AreUnchanged_AndANewIssueIsANewItem()
    {
        var answer = IssueFixtures.Read("jira", "search-jql.json");
        var (_, check, _) = Setup(_ => IssueFixtures.Answer(answer));

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Unchanged);

        var root = JsonNode(answer);
        var added = root["issues"]![0]!.DeepClone();
        added["key"] = "ENG-4";
        added["fields"]!["summary"] = "Burndown chart";
        added["fields"]!["updated"] = "2026-01-06T08:00:00.000+0000";
        root["issues"]!.AsArray().Insert(0, added);
        answer = root.ToJsonString();

        var changed = await check.CheckAsync();
        changed.Outcome.Should().Be(SourceCheckOutcome.Changed);
        changed.NewItems.Select(i => i.Key).Should().Equal("jira:ENG-4");
        check.Latest.Text.Should().Contain("| ENG-4 | Burndown chart |");
    }

    [Fact]
    public async Task AnUpdatedIssue_ChangesTheValidator_AndTheSameAnswerIsNotModified()
    {
        var answer = IssueFixtures.Read("jira", "search-jql.json");
        var (connector, check, _) = Setup(_ => IssueFixtures.Answer(answer));
        var first = await connector.FetchAsync(check.Source, null, default);

        (await connector.FetchAsync(check.Source, new ConnectorValidators(first.ETag, null), default)).NotModified.Should().BeTrue();

        answer = answer.Replace("2025-12-05T10:00:00.000+0000", "2026-01-07T10:00:00.000+0000");
        var second = await connector.FetchAsync(check.Source, new ConnectorValidators(first.ETag, null), default);
        second.NotModified.Should().BeFalse();
        second.ETag.Should().NotBe(first.ETag);
    }

    [Fact]
    public async Task AskingForAnotherField_ChangesTheValidator()
    {
        var (connector, check, _) = Setup(Cloud);
        var plain = await connector.FetchAsync(check.Source, null, default);
        var (withLabels, labelled, _) = Setup(Cloud, config: """{"jql":"project = ENG ORDER BY updated DESC","fields":["labels"]}""");

        var fetch = await withLabels.FetchAsync(labelled.Source, new ConnectorValidators(plain.ETag, null), default);

        fetch.NotModified.Should().BeFalse("the table has a new column");
    }

    [Fact]
    public async Task NoMatchingIssues_SayItInTheText()
    {
        var (connector, check, _) = Setup(_ => IssueFixtures.Answer("""{"issues":[],"isLast":true}"""));

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().Be("No Jira issues match this query.");
        fetch.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A401_MakesTheCredentialNeedReconnecting()
    {
        var (_, check, handler) = Setup(_ => IssueFixtures.Answer("""{"errorMessages":["Unauthorized"]}""", HttpStatusCode.Unauthorized));

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be("Jira account isn't connected any more. Connect it again.");
        _credentials.Refused.Should().ContainSingle();
        handler.Requests.Should().ContainSingle("a pasted token isn't refreshed");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "Jira answered 400: the JQL query isn't valid on this site, or names a field it doesn't have.")]
    [InlineData(HttpStatusCode.Forbidden, "Jira answered 403: this account can't search the site.")]
    [InlineData(HttpStatusCode.NotFound, "Jira answered 404: the site has no issue search at this address. Check the site's address and kind (Cloud or Data Center).")]
    [InlineData(HttpStatusCode.InternalServerError, "Jira answered 500.")]
    public async Task ARefusal_FailsTheCheck_WithoutJirasOwnText(HttpStatusCode status, string error)
    {
        var (_, check, _) = Setup(_ => IssueFixtures.Answer(IssueFixtures.Read("jira", "error-400.json"), status));

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be(error);
        result.Error.Should().NotContain("nosuchfield");
        _credentials.Refused.Should().BeEmpty();
    }

    [Fact]
    public async Task A429_PostponesTheCheck_ForRetryAfter()
    {
        var (_, check, _) = Setup(_ => IssueFixtures.Answer("{}", HttpStatusCode.TooManyRequests, ("Retry-After", "120")));

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Busy);
        result.RetryAfter.Should().Be(TimeSpan.FromSeconds(120));
        check.Snapshots.Snapshots.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"errorMessages":[]}""", "Jira's answer has no issues list. Check the site's kind (Cloud or Data Center).")]
    [InlineData("""<html>Log in</html>""", "Jira answered with something other than a search result. Check the site's address and kind (Cloud or Data Center).")]
    [InlineData("""{"issues":[{"id":"1","fields":{}}]}""", "Jira's answer holds an issue without a key.")]
    public async Task AnUnexpectedAnswer_FailsWithAClearMessage(string body, string error)
    {
        var (_, check, _) = Setup(_ => IssueFixtures.Answer(body));

        (await check.CheckAsync()).Error.Should().Be(error);
    }

    [Fact]
    public async Task AnAnswerOverTheCap_FailsWithAMessage()
    {
        var huge = "{\"issues\":[],\"padding\":\"" + new string('x', JiraConnector.MaxResponseBytes) + "\"}";
        var (_, check, _) = Setup(_ => IssueFixtures.Answer(huge));

        (await check.CheckAsync()).Error.Should().EndWith("is longer than 1,464 KB.");
    }

    [Fact]
    public async Task WithoutACredential_TheCheckSaysToConnectJira()
    {
        var handler = IssueFixtures.Handler(Cloud);
        var connector = new JiraConnector(new AtlassianApi(TestOutbound.On(handler), TestOutbound.Allow(), _credentials), NullLogger<JiraConnector>.Instance);
        var check = new ConnectorCheck(connector, ConnectorType.Jira, Config);

        (await check.CheckAsync()).Error.Should().Be("Connect Jira in this project's sources.");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ASiteWithoutHttps_IsNeverCalled()
    {
        var (_, check, handler) = Setup(Cloud, """{"site":"http://jira.internal.example.org","flavor":"datacenter"}""");

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().StartWith("The Jira account's site can't be used:").And.EndWith("Reconnect Jira.");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AnAllowlistedSite_MayUseHttp()
    {
        var (connector, check, handler) = Setup(Cloud, """{"site":"http://jira.internal.example.org","flavor":"datacenter"}""",
            allowedHost: "jira.internal.example.org");

        await connector.FetchAsync(check.Source, null, default);

        handler.Requests.Should().ContainSingle().Which.RequestUri!.ToString().Should().Be("http://jira.internal.example.org/rest/api/2/search");
    }

    [Fact]
    public async Task ASearchRedirect_IsRefused_AndTheTokenGoesNowhereElse()
    {
        var (_, check, handler) = Setup(_ => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
        {
            Headers = { Location = new Uri("https://elsewhere.example.org/collect") }
        });

        var result = await check.CheckAsync();

        result.Error.Should().Be("Jira answered 307.");
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(null, "A Jira source needs a JQL query")]
    [InlineData("""{"jql":"  "}""", "A Jira source needs a JQL query")]
    [InlineData("""{"jql":"project = ENG","maxItems":0}""", "maxItems must be a whole number from 1 to 100.")]
    [InlineData("""{"jql":"project = ENG","maxItems":101}""", "maxItems must be a whole number from 1 to 100.")]
    [InlineData("""{"jql":"project = ENG","maxItems":"5"}""", "maxItems must be a whole number from 1 to 100.")]
    [InlineData("""{"jql":"project = ENG","fields":"labels"}""", "fields is a list of Jira field IDs.")]
    [InlineData("""{"jql":"project = ENG","fields":["labels; DROP"]}""", "Each field is a Jira field ID")]
    [InlineData("""{"jql":"project = ENG","site":"https://evil.example.org"}""", "Unknown Jira setting 'site'.")]
    [InlineData("""{"jql":"project = ENG","token":"x"}""", "Unknown Jira setting 'token'.")]
    [InlineData("""{"jql":"project = ENG\u0000"}""", "The JQL query can't hold control characters.")]
    public void ValidateConfig_RefusesWhatJiraSourcesDontTake(string? config, string error) =>
        Connector().ValidateConfig(config).Should().StartWith(error);

    [Fact]
    public void ValidateConfig_LimitsTheJqlAndTheFields()
    {
        var connector = Connector();
        connector.ValidateConfig(JsonSerializer.Serialize(new { jql = new string('a', 2000) })).Should().BeNull();
        connector.ValidateConfig(JsonSerializer.Serialize(new { jql = new string('a', 2001) })).Should().Be("The JQL query is at most 2000 characters.");
        connector.ValidateConfig(JsonSerializer.Serialize(new { jql = "x", fields = Enumerable.Range(0, 15).Select(i => $"customfield_{i}") })).Should().BeNull();
        connector.ValidateConfig(JsonSerializer.Serialize(new { jql = "x", fields = Enumerable.Range(0, 16).Select(i => $"customfield_{i}") })).Should().Be("At most 15 fields.");
        connector.ValidateConfig(JsonSerializer.Serialize(new { jql = "x", fields = new[] { new string('a', 65) } })).Should().StartWith("Each field");
        connector.ValidateConfig("""{"jql":"project = ENG AND status != Done\nORDER BY updated DESC","maxItems":100,"fields":["labels","customfield_10016"]}""").Should().BeNull();
        connector.Destination(Config).Should().BeNull("the site is the credential's");
    }

    [Fact]
    public void TheCatalogEntry_MatchesTheSourcesUi()
    {
        var descriptor = Connector().Describe();

        descriptor.Should().BeEquivalentTo(new
        {
            Type = ConnectorType.Jira,
            Label = "Jira",
            Group = ConnectorGroup.Issues,
            CredentialProvider = "jira",
            Credential = CredentialNeed.Required,
            CredentialKinds = new[] { CredentialKind.Token },
            HookModes = new[] { HookMode.Jira },
            AppHook = false,
            ListsItems = true,
            Available = true
        });
        descriptor.Fields.Select(f => (f.Key, f.Kind, f.Required)).Should().Equal(
            ("jql", ConfigFieldKind.Textarea, true), ("maxItems", ConfigFieldKind.Number, false), ("fields", ConfigFieldKind.StringList, false));
        descriptor.Fields[2].Max.Should().Be(15);
        descriptor.Fields[2].MaxLength.Should().Be(64);
    }

    private JiraConnector Connector() =>
        new(new AtlassianApi(TestOutbound.On(IssueFixtures.Handler(Cloud)), TestOutbound.Allow(), _credentials), NullLogger<JiraConnector>.Instance);

    private static System.Text.Json.Nodes.JsonNode JsonNode(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!;
}
