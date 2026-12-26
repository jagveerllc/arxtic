using System.Net;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Linear;
using Arxtic.Tests.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors.Linear;

/// <summary>
/// The Linear connector (CONTRACTS C39.2) against the stub's fixtures: one fixed GraphQL query with a filter built from
/// the settings, the table and the items, the validator as the change signal, a refused key or token, and rate limits
/// by status or by error code.
/// </summary>
public class LinearConnectorTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeCredentialAccess _credentials = new();

    private (LinearConnector Connector, ConnectorCheck Check, FakeHttpMessageHandler Handler) Setup(
        Func<HttpRequestMessage, HttpResponseMessage> respond, string config = "{}", CredentialKind kind = CredentialKind.Token,
        LinearOptions? options = null)
    {
        var handler = IssueFixtures.Handler(respond);
        var connector = Connector(handler, options);
        var check = new ConnectorCheck(connector, ConnectorType.Linear, config);
        _credentials.With(check.Source.ProjectId, ConnectorType.Linear, kind == CredentialKind.Token ? "lin_api_key1" : "oauth-access-1", kind);
        return (connector, check, handler);
    }

    private LinearConnector Connector(FakeHttpMessageHandler handler, LinearOptions? options = null) =>
        new(Api(handler, options), _credentials, NullLogger<LinearConnector>.Instance);

    internal static LinearApi Api(FakeHttpMessageHandler handler, LinearOptions? options = null) =>
        new(TestOutbound.On(handler), Options.Create(options ?? new LinearOptions()), new ManualTimeProvider(Now));

    private static HttpResponseMessage Issues(HttpRequestMessage _) => IssueFixtures.Answer(IssueFixtures.Read("linear", "issues.json"));

    [Fact]
    public async Task AnApiKey_GoesBare_WithTheFixedQuery_AndAFilterBuiltFromTheSettings()
    {
        var (connector, check, handler) = Setup(Issues,
            """{"team":"ENG","states":["In Progress","Todo"],"labels":["customer"],"project":"Q4 launch","assignee":"me","maxItems":20}""");

        await connector.FetchAsync(check.Source, null, default);

        var request = handler.Requests.Should().ContainSingle().Subject;
        (request.Method, request.RequestUri!.ToString()).Should().Be((HttpMethod.Post, "https://api.linear.app/graphql"));
        request.Headers.GetValues("Authorization").Should().Equal("lin_api_key1");
        var body = JsonDocument.Parse(handler.RequestBodies[0]).RootElement;
        body.GetProperty("query").GetString().Should().Be(LinearApi.IssuesQuery);
        body.GetProperty("operationName").GetString().Should().Be("ArxticIssues");
        body.GetProperty("variables").GetProperty("first").GetInt32().Should().Be(20);
        body.GetProperty("variables").GetProperty("filter").GetRawText().Should().Be(
            """{"team":{"key":{"eqIgnoreCase":"ENG"}},"state":{"name":{"in":["In Progress","Todo"]}},"labels":{"some":{"name":{"in":["customer"]}}},"project":{"name":{"eqIgnoreCase":"Q4 launch"}},"assignee":{"isMe":{"eq":true}}}""");
    }

    [Fact]
    public async Task NoSettings_ReadTheLatest50_WithAnEmptyFilter()
    {
        var (connector, check, handler) = Setup(Issues, "{}");

        await connector.FetchAsync(check.Source, null, default);

        var variables = JsonDocument.Parse(handler.RequestBodies[0]).RootElement.GetProperty("variables");
        variables.GetProperty("filter").GetRawText().Should().Be("{}");
        variables.GetProperty("first").GetInt32().Should().Be(50);
    }

    [Fact]
    public async Task AnOAuthToken_GoesAsBearer()
    {
        var (connector, check, handler) = Setup(Issues, kind: CredentialKind.OAuth);

        await connector.FetchAsync(check.Source, null, default);

        handler.Requests[0].Headers.Authorization!.ToString().Should().Be("Bearer oauth-access-1");
    }

    [Fact]
    public async Task TheTextIsATable_AndEachIssueAnItem()
    {
        var (connector, check, _) = Setup(Issues);

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Text.Should().Be("""
            | ID | Title | State | Assignee | Updated |
            |---|---|---|---|---|
            | ENG-12 | Export the sprint report as CSV | In Progress | Mia Krystof | 2025-12-05 10:00 |
            | ENG-11 | Sprint board loads slowly | Todo | Unassigned | 2025-12-04 16:45 |
            | ENG-10 | Set up the sprint board | Done | Ada Lovelace | 2025-12-03 12:00 |

            """.ReplaceLineEndings("\n"));
        fetch.Items!.Select(i => i.Key).Should().Equal("linear:ENG-12", "linear:ENG-11", "linear:ENG-10");
        var first = fetch.Items![0];
        first.Title.Should().Be("ENG-12 Export the sprint report as CSV");
        first.Url.Should().Be("https://linear.app/acme/issue/ENG-12/export-the-sprint-report-as-csv");
        first.PublishedAt.Should().Be(new DateTimeOffset(2025, 12, 2, 9, 30, 0, TimeSpan.Zero));
        first.Text.Should().Be("""
            State: In Progress
            Assignee: Mia Krystof
            Priority: High

            Customers want the sprint report in a **spreadsheet**.

            - One row per issue
            - Story points as a number
            """.ReplaceLineEndings("\n"));
        fetch.Items[1].Text.Should().Be("State: Todo\nAssignee: Unassigned\nPriority: No priority");
        fetch.Items[2].Text.Should().StartWith("State: Done\nAssignee: Ada Lovelace\nPriority: Low\n\n## Columns");
        fetch.ETag.Should().MatchRegex("^linear:[0-9a-f]{64}$");
    }

    [Fact]
    public async Task TheSameIssues_AreUnchanged_AndANewIssueIsANewItem()
    {
        var answer = IssueFixtures.Read("linear", "issues.json");
        var (_, check, _) = Setup(_ => IssueFixtures.Answer(answer));

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Unchanged);

        answer = answer.Replace("\"nodes\": [", """
            "nodes": [{"identifier":"ENG-13","title":"Burndown chart","url":"https://linear.app/acme/issue/ENG-13/burndown-chart",
            "state":{"name":"Todo"},"assignee":null,"priority":3,"createdAt":"2026-01-06T08:00:00.000Z","updatedAt":"2026-01-06T08:00:00.000Z","description":null},
            """);
        var changed = await check.CheckAsync();

        changed.Outcome.Should().Be(SourceCheckOutcome.Changed);
        changed.NewItems.Select(i => i.Key).Should().Equal("linear:ENG-13");
        check.Latest.Items.Should().HaveCount(4);
    }

    [Fact]
    public async Task AnUpdatedIssue_ChangesTheValidator_AndTheSameAnswerIsNotModified()
    {
        var answer = IssueFixtures.Read("linear", "issues.json");
        var (connector, check, _) = Setup(_ => IssueFixtures.Answer(answer));
        var first = await connector.FetchAsync(check.Source, null, default);

        (await connector.FetchAsync(check.Source, new ConnectorValidators(first.ETag, null), default)).NotModified.Should().BeTrue();

        answer = answer.Replace("2025-12-05T10:00:00.000Z", "2026-01-06T11:00:00.000Z");
        (await connector.FetchAsync(check.Source, new ConnectorValidators(first.ETag, null), default)).ETag.Should().NotBe(first.ETag);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.OK)]
    public async Task ARefusedApiKey_NeedsReconnecting(HttpStatusCode status)
    {
        var (_, check, handler) = Setup(_ => IssueFixtures.Answer(IssueFixtures.Read("linear", "error-authentication.json"), status));

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be("Linear account isn't connected any more. Connect it again.");
        _credentials.Refused.Should().ContainSingle();
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ARefusedOAuthToken_IsRefreshedOnce_AndTriedAgain()
    {
        var calls = 0;
        var (connector, check, handler) = Setup(_ => ++calls == 1
            ? IssueFixtures.Answer(IssueFixtures.Read("linear", "error-authentication.json"), HttpStatusCode.Unauthorized)
            : IssueFixtures.Answer(IssueFixtures.Read("linear", "issues.json")), kind: CredentialKind.OAuth);
        _credentials.Renewed = "oauth-access-2";

        var fetch = await connector.FetchAsync(check.Source, null, default);

        fetch.Items.Should().HaveCount(3);
        handler.Requests.Select(r => r.Headers.Authorization!.ToString()).Should().Equal("Bearer oauth-access-1", "Bearer oauth-access-2");
    }

    [Fact]
    public async Task A429_PostponesTheCheck_ForRetryAfter()
    {
        var (_, check, _) = Setup(_ => IssueFixtures.Answer(IssueFixtures.Read("linear", "error-ratelimited.json"), HttpStatusCode.TooManyRequests,
            ("Retry-After", "90")));

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Busy);
        result.RetryAfter.Should().Be(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task ARatelimitedCode_WithoutRetryAfter_WaitsForTheWindowsReset()
    {
        var reset = Now.AddMinutes(3).ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (_, check, _) = Setup(_ => IssueFixtures.Answer(IssueFixtures.Read("linear", "error-ratelimited.json"), HttpStatusCode.BadRequest,
            ("X-RateLimit-Requests-Reset", reset)));

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Busy);
        result.RetryAfter.Should().Be(TimeSpan.FromMinutes(3));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"errors":[{"message":"Entity not found","extensions":{"code":"FORBIDDEN"}}]}""",
        "Linear answered FORBIDDEN: this account can't read those issues.")]
    [InlineData(HttpStatusCode.BadRequest, """{"errors":[{"message":"Variable \"$filter\" got invalid value; secret-detail","extensions":{"code":"GRAPHQL_VALIDATION_FAILED"}}]}""",
        "Linear refused the query (GRAPHQL_VALIDATION_FAILED).")]
    [InlineData(HttpStatusCode.BadRequest, """{"errors":[{"message":"secret-detail","extensions":{"code":"secret-detail lower case"}}]}""",
        "Linear refused the query (400).")]
    [InlineData(HttpStatusCode.InternalServerError, "<html>secret-detail</html>", "Linear answered 500.")]
    [InlineData(HttpStatusCode.OK, "<html>secret-detail</html>", "Linear answered with something other than GraphQL data.")]
    [InlineData(HttpStatusCode.OK, """{"data":{"viewer":null}}""", "Linear's answer has no issues list.")]
    [InlineData(HttpStatusCode.OK, """{"data":{"issues":{"nodes":[{"title":"x"}]}}}""", "Linear's answer holds an issue without an identifier.")]
    public async Task ARefusalOrAnUnexpectedAnswer_FailsWithoutLinearsOwnText(HttpStatusCode status, string body, string error)
    {
        var (_, check, _) = Setup(_ => IssueFixtures.Answer(body, status));

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be(error);
        result.Error.Should().NotContain("secret-detail");
        _credentials.Refused.Should().BeEmpty();
    }

    [Fact]
    public async Task ThePartialDataOfAnAnswerWithErrors_IsNeverRead()
    {
        var (_, check, _) = Setup(_ => IssueFixtures.Answer(
            """{"data":{"issues":{"nodes":[]}},"errors":[{"message":"x","extensions":{"code":"INTERNAL_SERVER_ERROR"}}]}"""));

        (await check.CheckAsync()).Error.Should().Be("Linear refused the query (INTERNAL_SERVER_ERROR).");
    }

    [Fact]
    public async Task AnotherApiBaseUrl_IsWhereTheQueryGoes()
    {
        var (connector, check, handler) = Setup(Issues, options: new LinearOptions { ApiBaseUrl = "https://linear.internal.example.org/api/" });

        await connector.FetchAsync(check.Source, null, default);

        handler.Requests[0].RequestUri!.ToString().Should().Be("https://linear.internal.example.org/api/graphql");
    }

    [Theory]
    [InlineData("""{"query":"{ users { nodes { email } } }"}""", "Unknown Linear setting 'query'.")]
    [InlineData("""{"filter":{"team":{"key":{"eq":"ENG"}}}}""", "Unknown Linear setting 'filter'.")]
    [InlineData("""{"team":"ENG","variables":{}}""", "Unknown Linear setting 'variables'.")]
    [InlineData("""{"team":{"key":"ENG"}}""", "team is a name of at most 100 characters.")]
    [InlineData("""{"states":"Todo"}""", "states is a list of names.")]
    [InlineData("""{"labels":["ok",""]}""", "Each of labels is a name of 1 to 100 characters on one line.")]
    [InlineData("""{"labels":["line\nbreak"]}""", "Each of labels is a name of 1 to 100 characters on one line.")]
    [InlineData("""{"assignee":"someone@example.org"}""", "assignee is \"me\"")]
    [InlineData("""{"maxItems":0}""", "maxItems must be a whole number from 1 to 100.")]
    [InlineData("""{"maxItems":101}""", "maxItems must be a whole number from 1 to 100.")]
    [InlineData("""[]""", "A Linear source's settings are a JSON object")]
    public void ValidateConfig_RefusesRawGraphQl_AndAnythingElseLinearSourcesDontTake(string config, string error) =>
        Connector(IssueFixtures.Handler(Issues)).ValidateConfig(config).Should().StartWith(error);

    [Fact]
    public void ValidateConfig_LimitsTheLists()
    {
        var connector = Connector(IssueFixtures.Handler(Issues));
        connector.ValidateConfig(null).Should().BeNull("every issue the account can read");
        connector.ValidateConfig("""{"team":"ENG","states":["In Progress","Todo"],"labels":["customer"],"project":"Q4 launch","assignee":"me","maxItems":50}""")
            .Should().BeNull();
        connector.ValidateConfig(JsonSerializer.Serialize(new { states = Enumerable.Range(0, 20).Select(i => $"State {i}") })).Should().BeNull();
        connector.ValidateConfig(JsonSerializer.Serialize(new { states = Enumerable.Range(0, 21).Select(i => $"State {i}") }))
            .Should().Be("states holds at most 20 names.");
        connector.ValidateConfig(JsonSerializer.Serialize(new { project = new string('p', 100) })).Should().BeNull();
        connector.ValidateConfig(JsonSerializer.Serialize(new { project = new string('p', 101) })).Should().Be("project is at most 100 characters on one line.");
        connector.Destination("{}").Should().BeNull();
    }

    [Fact]
    public void TheCatalogEntry_OffersOAuth_OnlyWhenItsClientIsSet()
    {
        var tokens = Connector(IssueFixtures.Handler(Issues)).Describe();
        var both = Connector(IssueFixtures.Handler(Issues), new LinearOptions { ClientId = "id", ClientSecret = "secret" }).Describe();

        tokens.Should().BeEquivalentTo(new
        {
            Type = ConnectorType.Linear,
            Label = "Linear",
            Group = ConnectorGroup.Issues,
            CredentialProvider = "linear",
            Credential = CredentialNeed.Required,
            CredentialKinds = new[] { CredentialKind.Token },
            HookModes = new[] { HookMode.Linear },
            AppHook = false,
            ListsItems = true,
            Available = true
        });
        both.CredentialKinds.Should().Equal(CredentialKind.Token, CredentialKind.OAuth);
        tokens.Fields.Select(f => (f.Key, f.Kind)).Should().Equal(("team", ConfigFieldKind.Text), ("states", ConfigFieldKind.StringList),
            ("labels", ConfigFieldKind.StringList), ("project", ConfigFieldKind.Text), ("assignee", ConfigFieldKind.Select),
            ("maxItems", ConfigFieldKind.Number));
        tokens.Fields.Should().OnlyContain(f => !f.Required);
    }
}
