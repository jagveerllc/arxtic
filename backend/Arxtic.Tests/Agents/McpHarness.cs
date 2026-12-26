using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Tools;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Sharing;
using Arxtic.Tests.TestSupport;
using Arxtic.Tests.Tools;
using FluentAssertions;
using Jagveer.Platform.Runtime.Keys;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;

namespace Arxtic.Tests.Agents;

/// <summary>
/// The API in memory with the tools (<see cref="ToolsHarness"/>: Owner, Admin, Member and Viewer of Acme, Otto owning
/// Other, OIDC sign-in), and API keys in memory. Keys are made through the REST
/// routes as their person; MCP sessions use the SDK's own client over Streamable HTTP, or raw JSON-RPC posts where a
/// test needs the HTTP answer itself.
/// </summary>
public sealed class McpHarness : IAsyncDisposable
{
    public ToolsHarness Tools { get; }

    /// <summary>The calls <see cref="FakeWriteTool"/> (registered after the real tools) accepted.</summary>
    public FakeWriteTool.Recorder Writes { get; } = new();

    public McpHarness(Dictionary<string, string?>? settings = null, Action<IServiceCollection>? more = null)
    {
        Tools = new ToolsHarness(settings, services =>
        {
            services.AddSingleton(Writes);
            services.AddScoped<IArxticTool, FakeWriteTool>();
            more?.Invoke(services);
        });
    }

    /// <summary>Changes a member's role in Acme (or <paramref name="workspace"/>).</summary>
    public void SetRole(User user, WorkspaceRole role, Workspace? workspace = null) =>
        Factory.Workspaces.Members.Single(m => m.UserId == user.Id && m.WorkspaceId == (workspace ?? Acme).Id).SetRole(role);

    public void RemoveMember(User user, Workspace? workspace = null) =>
        Factory.Workspaces.Members.RemoveAll(m => m.UserId == user.Id && m.WorkspaceId == (workspace ?? Acme).Id);

    public ArxticApiFactory Factory => Tools.Live.Factory;
    public User Owner => Tools.Owner;
    public User Admin => Tools.Admin;
    public User Member => Tools.Member;
    public User Viewer => Tools.Viewer;
    public User Outsider => Tools.Outsider;
    public Workspace Acme => Tools.Acme;
    public Workspace Other => Tools.Other;

    public HttpClient As(User user) => Tools.Collaboration.As(user);

    public string Url(string path, Workspace? workspace = null) => Tools.Collaboration.Url(path, workspace);

    /// <summary>Makes a key through <c>POST api-keys</c> as <paramref name="user"/> and returns its value.</summary>
    public async Task<string> TokenAsync(User user, string[]? scopes = null, Workspace? workspace = null, string name = "Claude")
    {
        var response = await As(user).PostAsJsonAsync(Url("api-keys", workspace),
            new { name, scopes = scopes ?? ["read", "comment", "suggest", "apply", "manage"], expiresInDays = 30 });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
    }

    /// <summary>What is kept of a key.</summary>
    public ApiKey Stored(string key) => Factory.ApiKeys().Single(k => k.Hash == SecretTokens.Hash(key));

    /// <summary>A key of Max's that expired a second ago.</summary>
    public string Expired()
    {
        var (secret, now) = (SecretTokens.Create("arxtic_key_"), DateTimeOffset.UtcNow);
        Factory.Add(new ApiKey
        {
            Id = Guid.NewGuid(), Subject = Member.Sub, WorkspaceId = Acme.ExternalId, Name = "Old", Prefix = secret[..17], Hash = SecretTokens.Hash(secret),
            Scopes = ["read"], CreatedAt = now.AddDays(-30), ExpiresAt = now.AddSeconds(-1)
        });
        return secret;
    }

    /// <summary>An MCP session with the SDK's client, over Streamable HTTP with the bearer.</summary>
    public async Task<McpClient> ConnectAsync(string bearer)
    {
        var http = Factory.CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {bearer}" }
        }, http, NullLoggerFactory.Instance, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    /// <summary>One JSON-RPC message posted to <c>/mcp</c> as a client would, with <paramref name="bearer"/> when set.</summary>
    public async Task<HttpResponseMessage> PostAsync(string? bearer, object message, string path = "/mcp")
    {
        var http = Factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(message), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await http.SendAsync(request);
    }

    /// <summary>One <c>GET</c> with this bearer.</summary>
    public async Task<HttpResponseMessage> GetAsync(string bearer, string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await Factory.CreateClient().SendAsync(request);
    }

    /// <summary>An <c>initialize</c> request, the first message of a session.</summary>
    public static object Initialize(int id = 1) => new
    {
        jsonrpc = "2.0",
        id,
        method = "initialize",
        @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1.0" } }
    };

    /// <summary>The JSON-RPC answer in a response, whether it came as JSON or as one SSE event.</summary>
    public static async Task<JsonElement> ReadMessageAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            body = string.Join("\n", body.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l["data:".Length..].Trim()));
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    public ValueTask DisposeAsync() => Tools.DisposeAsync();
}
