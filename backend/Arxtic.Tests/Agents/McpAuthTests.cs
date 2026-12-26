using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Agents;
using Arxtic.Application.Entitlements;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Agents;

/// <summary>
/// Who gets through <c>/mcp</c> with an API key (CONTRACTS C27.2, C27.4), checked again on every request: a key that isn't
/// valid is 401, one whose person left or whose plan lacks agents is 403. Requests are at most 1 MiB, and no log line holds a
/// key.
/// </summary>
public sealed class McpAuthTests : IAsyncLifetime
{
    private readonly CapturingLogs _logs = new();
    private readonly McpHarness _h;

    public McpAuthTests()
    {
        _h = new McpHarness(
            new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Trace" },
            services => services.AddSingleton<ILoggerProvider>(_logs));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task A_key_opens_mcp()
    {
        var token = await _h.TokenAsync(_h.Member, ["read"]);

        var first = await _h.PostAsync(token, McpHarness.Initialize());
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        (await McpHarness.ReadMessageAsync(first)).GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString().Should().Be("arxtic");
        _h.Stored(token).LastUsedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task No_token_or_a_bad_one_is_401_with_a_bearer_challenge()
    {
        var none = await _h.PostAsync(null, McpHarness.Initialize());
        none.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Challenge(none).Should().StartWith("Bearer").And.NotContain("error");

        foreach (var bad in new[] { "arxtic_key_short", SecretTokens.Create("arxtic_key_"), "not-a-token", "arxtic_key_" + new string('A', 43) + " " })
        {
            var response = await _h.PostAsync(bad, McpHarness.Initialize());
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, bad);
            Challenge(response).Should().StartWith("Bearer error=\"invalid_token\"");
        }
    }

    [Fact]
    public async Task The_spas_own_access_token_never_opens_mcp()
    {
        var spa = OidcTestTokens.Token(_h.Member.Sub, name: _h.Member.Name);
        var response = await _h.PostAsync(spa, McpHarness.Initialize());
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_expired_or_revoked_token_is_refused()
    {
        (await _h.PostAsync(_h.Expired(), McpHarness.Initialize())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var token = await _h.TokenAsync(_h.Member, ["read"]);
        (await _h.PostAsync(token, McpHarness.Initialize())).StatusCode.Should().Be(HttpStatusCode.OK);
        var revoke = await _h.As(_h.Member).DeleteAsync(_h.Url($"api-keys/{_h.Stored(token).Id}"));
        revoke.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var after = await _h.PostAsync(token, McpHarness.Initialize());
        after.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_member_removed_mid_session_or_a_deleted_workspace_is_refused()
    {
        const string left = "Its owner isn't a member of the workspace any more.";
        var token = await _h.TokenAsync(_h.Member, ["read"]);
        Assert.Null(await RefusalAsync(token));
        _h.RemoveMember(_h.Member);
        Assert.Equal(left, await RefusalAsync(token));

        var owners = await _h.TokenAsync(_h.Owner, ["read"]);
        Assert.Null(await RefusalAsync(owners));
        _h.Acme.MarkDeleted(DateTime.UtcNow);
        Assert.Equal(left, await RefusalAsync(owners));
    }

    [Fact]
    public async Task A_plan_without_agents_or_without_arxtic_stops_every_token_at_once()
    {
        var token = await _h.TokenAsync(_h.Member, ["read"]);
        Assert.Null(await RefusalAsync(token));

        TestWorkspaces.SetPlan(_h.Acme, TestWorkspaces.Without(EntitlementKeys.Features.Agents));
        Assert.Equal("API keys and agents aren't included in this workspace's plan.", await RefusalAsync(token));

        TestWorkspaces.SetPlan(_h.Acme, null);
        Assert.NotNull(await RefusalAsync(token));

        TestWorkspaces.SetPlan(_h.Acme, TestWorkspaces.Everything);
        Assert.Null(await RefusalAsync(token));
    }

    [Fact]
    public void A_request_has_at_most_one_mebibyte()
    {
        // The test server doesn't enforce it, Kestrel does.
        _h.Factory.CreateClient();
        var endpoint = _h.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .First(e => e.RoutePattern.RawText!.Trim('/') == "mcp");
        Assert.Equal(1024 * 1024, endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize);
    }

    [Fact]
    public async Task No_log_line_holds_a_token_or_its_hash()
    {
        var documentId = await _h.Tools.DocumentAsync();
        var token = await _h.TokenAsync(_h.Member, ["read"]);
        await using (var client = await _h.ConnectAsync(token))
            await client.CallToolAsync("read_document", new Dictionary<string, object?> { ["documentId"] = documentId });
        var api = _h.Factory.CreateClient();
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await api.GetAsync(_h.Url("documents"));
        await _h.As(_h.Member).DeleteAsync(_h.Url($"api-keys/{_h.Stored(token).Id}"));
        await _h.PostAsync(token, McpHarness.Initialize());

        var lines = _logs.Lines();
        lines.Should().Contain(l => l.Contains("Tool read_document"), "the tool layer logs the call");
        var secret = token["arxtic_key_".Length..];
        lines.Should().NotContain(l => l.Contains(secret), "the token is never logged");
        lines.Should().NotContain(l => l.Contains(SecretTokens.Hash(token)), "nor its hash");
    }

    /// <summary>Why the token's tools can't be listed, or null when they can.</summary>
    private async Task<string?> RefusalAsync(string token)
    {
        var response = await _h.PostAsync(token, ToolsList());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var message = await McpHarness.ReadMessageAsync(response);
        return message.TryGetProperty("error", out var error) ? error.GetProperty("message").GetString() : null;
    }

    private static object ToolsList(int id = 7) => new { jsonrpc = "2.0", id, method = "tools/list", @params = new { } };

    private static string Challenge(HttpResponseMessage response) => response.Headers.WwwAuthenticate.ToString();

    private sealed class CapturingLogs : ILoggerProvider
    {
        private readonly List<string> _lines = [];

        public List<string> Lines()
        {
            lock (_lines)
                return [.. _lines];
        }

        public ILogger CreateLogger(string categoryName) => new Logger(_lines, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(List<string> lines, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var line = new StringBuilder($"{category}: {formatter(state, exception)}");
                if (state is IEnumerable<KeyValuePair<string, object?>> values)
                    foreach (var (key, value) in values)
                        line.Append($" {key}={value}");
                if (exception is not null)
                    line.Append(' ').Append(exception);
                lock (lines)
                    lines.Add(line.ToString());
            }
        }
    }
}
