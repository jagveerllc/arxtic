using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arxtic.Api.Endpoints;
using Arxtic.Application.Common;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Arxtic.Tests.Sources.Hooks;

/// <summary>
/// The hook routes through the real API (CONTRACTS C32, C34), in OIDC mode, so a bearer secret on an anonymous route
/// meets the JWT handler first. Every anonymous refusal is the same 404; the per-IP limit comes before the
/// lookup and the per-hook limit after verification; a hook only ever asks for a source check.
/// </summary>
public sealed class HookApiTests : IAsyncLifetime
{
    private const string PublicUrl = "https://arxtic.example.org";

    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly InMemoryJobRepository _jobs = new();
    private readonly InMemorySourceHookStore _hooks = new();
    private readonly FakeSourceCheckRequests _checks = new();
    private readonly CapturedLogs _logs = new();
    private readonly User _member = new("user|max", "Max", "max@example.com");
    private readonly User _viewer = new("user|vera", "Vera", "vera@example.com");
    private readonly User _outsider = new("user|otto", "Otto", "otto@example.com");
    private ArxticApiFactory _factory = null!;
    private Workspace _acme = null!;
    private Project _roadmap = null!;
    private Source _page = null!;
    private Source _repo = null!;

    /// <summary>Settings for this run; a test that needs others builds its own factory with <see cref="Factory"/>.</summary>
    private Dictionary<string, string?> Settings { get; } = new()
    {
        ["App:PublicUrl"] = PublicUrl,
        ["Sources:Hooks:Enabled"] = "true"
    };

    /// <summary>The real check requests on in-memory jobs instead of <see cref="_checks"/>.</summary>
    private bool RealCheckRequests { get; set; }

    public Task InitializeAsync()
    {
        _factory = Factory();
        return Task.CompletedTask;
    }

    private ArxticApiFactory Factory()
    {
        var factory = new ArxticApiFactory(
            Settings,
            services =>
            {
                services.AddTransient<IStartupFilter, TestRemoteIpStartupFilter>();
                services.AddSingleton<IProjectRepository>(_projects);
                services.AddSingleton<ISourceRepository>(_sources);
                services.AddSingleton<ISourceSnapshotRepository>(new InMemorySourceSnapshotRepository());
                services.AddSingleton<IDocumentRepository>(_documents);
                var store = services.AddInMemoryLiveSections(jobs: _jobs);
                store.Documents = _documents;
                store.Sources = _sources;
                store.Projects = _projects;
                store.Jobs = _jobs;
                services.AddSingleton<ISourceHookStore>(_hooks);
                services.AddSingleton<ILoggerProvider>(_logs);
                if (!RealCheckRequests)
                    services.Replace(ServiceDescriptor.Singleton<ISourceCheckRequests>(_checks));
            });
        factory.Users.Users.AddRange([_member, _viewer, _outsider]);
        _acme = factory.Workspaces.AddTeam("Acme", _member.Id);
        factory.Workspaces.AddMember(_acme, _viewer, WorkspaceRole.Viewer);
        factory.Workspaces.AddTeam("Other", _outsider.Id);
        _roadmap = new Project("Roadmap", _acme.Id, _member.Id);
        _projects.Projects.Clear();
        _projects.Projects.Add(_roadmap);
        _sources.Sources.Clear();
        _page = new Source(_roadmap.Id, ConnectorType.WebPage, "Pricing", """{"url":"https://example.com/pricing"}""");
        _repo = new Source(_roadmap.Id, ConnectorType.GitHub, "Hello", """{"owner":"octo-org","repo":"hello-world"}""");
        _sources.Sources.AddRange([_page, _repo]);
        return factory;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private HttpClient As(User user) => OidcTestTokens.Client(_factory, OidcTestTokens.Token(user.Sub, name: user.Name));

    private string SourcePath(Source source) => $"/api/workspaces/{_acme.Slug}/projects/{_roadmap.Id}/sources/{source.Id}";

    private async Task<JsonElement> CreateHook(Source source, string mode = "Token", bool enabled = true)
    {
        var response = await As(_member).PutAsJsonAsync($"{SourcePath(source)}/hook", new { mode, enabled });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string HookPath(JsonElement hook) => new Uri(hook.GetProperty("url").GetString()!).AbsolutePath;

    private Task<HttpResponseMessage> Post(string path, string body = "{}", Dictionary<string, string>? headers = null, string ip = "203.0.113.7")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add(TestRemoteIpStartupFilter.Header, ip);
        foreach (var (name, value) in headers ?? [])
            request.Headers.TryAddWithoutValidation(name, value);
        return _factory.CreateClient().SendAsync(request);
    }

    private static string Sign(string body, string secret) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    // ---- Token mode ----

    [Theory]
    [InlineData("bearer")]
    [InlineData("header")]
    [InlineData("path")]
    public async Task AToken_InEachForm_IsAccepted_WithA200(string form)
    {
        var hook = await CreateHook(_page);
        var secret = hook.GetProperty("secret").GetString()!;
        var path = HookPath(hook);

        var response = form switch
        {
            "bearer" => await Post(path, headers: new() { ["Authorization"] = $"Bearer {secret}" }),
            "header" => await Post(path, headers: new() { ["X-Arxtic-Hook-Token"] = secret }),
            _ => await Post(new Uri(hook.GetProperty("urlWithToken").GetString()!).AbsolutePath)
        };

        await response.AssertPlainAsync(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        _checks.Requests.Should().Equal((_page.Id, TriggerType.Webhook, (Guid?)null));
        _hooks.Hooks[_page.Id].LastReceivedAt.Should().NotBeNull();
        _hooks.Hooks[_page.Id].LastAcceptedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task EveryRefusal_IsTheSameEmpty404_AndAsksForNothing()
    {
        var hook = await CreateHook(_page);
        var secret = hook.GetProperty("secret").GetString()!;
        var path = HookPath(hook);
        var unknown = HookEndpoints.HookPathPrefix + HookSecrets.NewHookId();
        var bearer = new Dictionary<string, string> { ["Authorization"] = $"Bearer {secret}" };

        var refusals = new List<HttpResponseMessage>
        {
            await Post(unknown, headers: bearer),
            await Post(HookEndpoints.HookPathPrefix + "not-a-hook-id", headers: bearer),
            await Post(path),
            await Post(path, headers: new() { ["Authorization"] = "Bearer wrong" }),
            await Post(path, headers: new() { ["X-Arxtic-Hook-Token"] = secret[..^1] }),
            await Post($"{path}/wrong"),
            await Post($"{unknown}/{secret}"),
        };

        foreach (var response in refusals)
            await response.AssertPlainAsync(HttpStatusCode.NotFound);
        _checks.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ADisabledHook_ADeletedSourceOrWorkspace_OrAPlanWithoutHooks_Is404()
    {
        var hook = await CreateHook(_page, enabled: false);
        var bearer = new Dictionary<string, string> { ["Authorization"] = $"Bearer {hook.GetProperty("secret").GetString()}" };
        var path = HookPath(hook);
        await (await Post(path, headers: bearer)).AssertPlainAsync(HttpStatusCode.NotFound);

        await As(_member).PutAsJsonAsync($"{SourcePath(_page)}/hook", new { mode = "Token", enabled = true });
        await (await Post(path, headers: bearer)).AssertPlainAsync(HttpStatusCode.OK);

        TestWorkspaces.SetPlan(_acme, TestWorkspaces.Without(EntitlementKeys.Features.SourceHooks));
        await (await Post(path, headers: bearer)).AssertPlainAsync(HttpStatusCode.NotFound);
        TestWorkspaces.SetPlan(_acme, TestWorkspaces.Everything);

        TestWorkspaces.SetPlan(_acme, null);
        await (await Post(path, headers: bearer)).AssertPlainAsync(HttpStatusCode.NotFound);
        TestWorkspaces.SetPlan(_acme, TestWorkspaces.Everything);

        _acme.MarkDeleted(DateTime.UtcNow);
        await (await Post(path, headers: bearer)).AssertPlainAsync(HttpStatusCode.NotFound);

        _sources.Sources.Remove(_page);
        await (await Post(path, headers: bearer)).AssertPlainAsync(HttpStatusCode.NotFound);
        _checks.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task WithHooksOff_TheRoutesAre404()
    {
        var hook = await CreateHook(_page);
        var bearer = new Dictionary<string, string> { ["Authorization"] = $"Bearer {hook.GetProperty("secret").GetString()}" };
        await _factory.DisposeAsync();
        Settings["Sources:Hooks:Enabled"] = "false";
        _factory = Factory();

        await (await Post(HookPath(hook), headers: bearer)).AssertPlainAsync(HttpStatusCode.NotFound);
        (await As(_member).GetAsync($"{SourcePath(_page)}/hook")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_member).PutAsJsonAsync($"{SourcePath(_page)}/hook", new { mode = "Token" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var config = await _factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/config");
        config.GetProperty("settings").GetProperty("hooks").GetBoolean().Should().BeFalse();
        _checks.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AfterRotation_TheOldIdAndSecretStop_AndTheNewOnesWork()
    {
        var old = await CreateHook(_page);
        var rotated = await (await As(_member).PostAsync($"{SourcePath(_page)}/hook/rotate", null)).Content.ReadFromJsonAsync<JsonElement>();

        rotated.GetProperty("url").GetString().Should().NotBe(old.GetProperty("url").GetString());
        rotated.GetProperty("secret").GetString().Should().NotBe(old.GetProperty("secret").GetString());
        await (await Post(new Uri(old.GetProperty("urlWithToken").GetString()!).AbsolutePath)).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await Post(HookPath(rotated), headers: new() { ["X-Arxtic-Hook-Token"] = old.GetProperty("secret").GetString()! })).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await Post(new Uri(rotated.GetProperty("urlWithToken").GetString()!).AbsolutePath)).AssertPlainAsync(HttpStatusCode.OK);
        _checks.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ASecretThatNoLongerDecrypts_IsRefused()
    {
        var hook = await CreateHook(_page);
        // Copied from another source's row: bound to that source, so it doesn't decrypt here.
        _hooks.Hooks[_page.Id].Configure(HookMode.Token, enabled: true,
            TestCredentials.App().Seal(StoredSecrets.Hook, _repo.Id, hook.GetProperty("secret").GetString()!));

        await (await Post(new Uri(hook.GetProperty("urlWithToken").GetString()!).AbsolutePath)).AssertPlainAsync(HttpStatusCode.NotFound);
    }

    // ---- GitHub mode ----

    [Fact]
    public async Task GitHubMode_ChecksTheSignature_AndIgnoresAReplay()
    {
        var hook = await CreateHook(_repo, "GitHub");
        hook.GetProperty("instructions").GetString().Should().Be("github");
        hook.GetProperty("urlWithToken").ValueKind.Should().Be(JsonValueKind.Null);
        var secret = hook.GetProperty("secret").GetString()!;
        var path = HookPath(hook);
        var push = """{"ref":"refs/heads/main","repository":{"full_name":"octo-org/hello-world","default_branch":"main"},"commits":[{"modified":["README.md"]}]}""";
        Dictionary<string, string> Headers(string signature, string delivery = "d-1") =>
            new() { ["X-GitHub-Event"] = "push", ["X-GitHub-Delivery"] = delivery, ["X-Hub-Signature-256"] = signature };

        await (await Post(path, push, Headers(Sign(push, secret)))).AssertPlainAsync(HttpStatusCode.OK);
        await (await Post(path, push, Headers(Sign(push, secret)))).AssertPlainAsync(HttpStatusCode.OK);
        _checks.Requests.Should().ContainSingle("the replayed delivery asks for nothing");

        await (await Post(path, push, Headers(Sign(push, "wrong"), "d-2"))).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await Post(path, push.Replace("main", "evil"), Headers(Sign(push, secret), "d-3"))).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await Post(path, push, new() { ["X-GitHub-Event"] = "push", ["X-GitHub-Delivery"] = "d-4" })).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await Post(path, push, new() { ["Authorization"] = $"Bearer {secret}" })).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await Post($"{path}/{secret}", push, Headers(Sign(push, secret), "d-5"))).AssertPlainAsync(HttpStatusCode.NotFound);
        _checks.Requests.Should().ContainSingle();
        _hooks.Deliveries.Should().ContainSingle().Which.Key.Should().Be($"{path[HookEndpoints.HookPathPrefix.Length..]}/d-1");
    }

    [Fact]
    public async Task GitHubMode_APingOrAPushElsewhere_IsAccepted_AndAsksForNothing()
    {
        var hook = await CreateHook(_repo, "GitHub");
        var secret = hook.GetProperty("secret").GetString()!;
        var ping = """{"zen":"Design for failure.","hook_id":1,"repository":{"full_name":"octo-org/hello-world"}}""";
        var elsewhere = """{"ref":"refs/heads/feature","repository":{"full_name":"octo-org/hello-world","default_branch":"main"},"commits":[]}""";

        await (await Post(HookPath(hook), ping, new() { ["X-GitHub-Event"] = "ping", ["X-Hub-Signature-256"] = Sign(ping, secret) })).AssertPlainAsync(HttpStatusCode.OK);
        await (await Post(HookPath(hook), elsewhere, new() { ["X-GitHub-Event"] = "push", ["X-Hub-Signature-256"] = Sign(elsewhere, secret) })).AssertPlainAsync(HttpStatusCode.OK);

        _checks.Requests.Should().BeEmpty();
        _hooks.Hooks[_repo.Id].LastReceivedAt.Should().NotBeNull();
        _hooks.Hooks[_repo.Id].LastAcceptedAt.Should().BeNull();
    }

    // ---- Limits and size ----

    [Fact]
    public async Task ThePerIpLimit_ComesBeforeTheLookup()
    {
        await _factory.DisposeAsync();
        Settings["Sources:Hooks:RequestsPerMinutePerIp"] = "3";
        _factory = Factory();
        var unknown = HookEndpoints.HookPathPrefix + HookSecrets.NewHookId();

        for (var i = 0; i < 3; i++)
            await (await Post(unknown)).AssertPlainAsync(HttpStatusCode.NotFound);
        var limited = await Post(unknown);

        await limited.AssertPlainAsync(HttpStatusCode.TooManyRequests);
        int.Parse(limited.Headers.GetValues("Retry-After").Single()).Should().BeInRange(1, 60);
        _hooks.HookIdLookups.Should().Be(3, "the fourth request was refused before any lookup");
        await (await Post(unknown, ip: "198.51.100.9")).AssertPlainAsync(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task EachRoute_HasItsOwnLimitPerAddress_SoTokenSpamCantStarveTheSignedProviders()
    {
        await _factory.DisposeAsync();
        Settings["Sources:Hooks:RequestsPerMinutePerIp"] = "2";
        _factory = Factory();
        var unknown = HookEndpoints.HookPathPrefix + HookSecrets.NewHookId();

        // One client, through one proxy address, uses up what a URL with a token gets.
        for (var i = 0; i < 2; i++)
            await (await Post(unknown + "/a-token")).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await Post(unknown + "/a-token")).AssertPlainAsync(HttpStatusCode.TooManyRequests);

        // The other addresses still answer from there (404 here: unknown hooks, apps not set up).
        await (await Post(unknown, headers: new() { ["Linear-Signature"] = "00" })).AssertPlainAsync(HttpStatusCode.NotFound);
        foreach (var route in new[] { "/api/hooks/github", "/api/hooks/slack", "/api/hooks/email" })
        {
            (await Post(route)).StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests, route);
            (await Post(route)).StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests, route);
            (await Post(route)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, route);
        }
    }

    [Fact]
    public async Task ThePerHookLimit_CountsOnlyVerifiedRequests()
    {
        await _factory.DisposeAsync();
        Settings["Sources:Hooks:RequestsPerMinutePerHook"] = "2";
        _factory = Factory();
        var hook = await CreateHook(_page);
        var path = HookPath(hook);
        var good = new Dictionary<string, string> { ["X-Arxtic-Hook-Token"] = hook.GetProperty("secret").GetString()! };

        for (var i = 0; i < 5; i++)
            await (await Post(path, headers: new() { ["X-Arxtic-Hook-Token"] = "wrong" })).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await Post(path, headers: good)).AssertPlainAsync(HttpStatusCode.OK);
        await (await Post(path, headers: good)).AssertPlainAsync(HttpStatusCode.OK);
        var limited = await Post(path, headers: good);

        await limited.AssertPlainAsync(HttpStatusCode.TooManyRequests);
        int.Parse(limited.Headers.GetValues("Retry-After").Single()).Should().BeInRange(1, 60);
        _checks.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task ABodyOverTheCap_Is413()
    {
        await _factory.DisposeAsync();
        Settings["Sources:Hooks:MaxBodyBytes"] = "65536";
        _factory = Factory();
        var hook = await CreateHook(_page);
        var good = new Dictionary<string, string> { ["X-Arxtic-Hook-Token"] = hook.GetProperty("secret").GetString()! };

        await (await Post(HookPath(hook), new string('x', 65_537), good)).AssertPlainAsync(HttpStatusCode.RequestEntityTooLarge);
        await (await Post(HookPath(hook), new string('x', 65_536), good)).AssertPlainAsync(HttpStatusCode.OK);

        // Without a Content-Length, the cap applies as the body is read.
        var chunked = new HttpRequestMessage(HttpMethod.Post, HookPath(hook))
        {
            Content = new StreamContent(new MemoryStream(new byte[70_000]))
        };
        chunked.Headers.TransferEncodingChunked = true;
        chunked.Headers.Add("X-Arxtic-Hook-Token", good["X-Arxtic-Hook-Token"]);
        await (await _factory.CreateClient().SendAsync(chunked)).AssertPlainAsync(HttpStatusCode.RequestEntityTooLarge);
        _checks.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task AHook_OnlyEverQueuesASourceCheck()
    {
        await _factory.DisposeAsync();
        RealCheckRequests = true;
        _factory = Factory();
        var document = new Document(_acme.Id, _roadmap.Id, "Brief", _member.Id);
        _documents.Documents.Add(document);
        var section = new LiveSection(document.Id, _acme.Id, "S", "Keep", LiveSectionMode.KeepCurrent, ChangesMode.ApplyAutomatically,
            SectionRhythm.OnChange(), AddPosition.Top, _member.Id, DateTime.UtcNow, DateTime.UtcNow);
        section.SetInputs([new(SectionInputKind.Source, _page.Id)], DateTime.UtcNow);
        _factory.Services.GetRequiredService<ILiveSectionRepository>().As<InMemoryLiveSectionRepository>().Store.Sections.Add(section);
        _factory.Services.GetRequiredService<ILiveSectionRepository>().As<InMemoryLiveSectionRepository>().Store.Workspaces = _factory.Workspaces;
        var hook = await CreateHook(_page);

        for (var i = 0; i < 5; i++)
            await (await Post(new Uri(hook.GetProperty("urlWithToken").GetString()!).AbsolutePath)).AssertPlainAsync(HttpStatusCode.OK);

        _jobs.Jobs.Should().ContainSingle().Which.Should().Match<UpdateJob>(j =>
            j.Kind == JobKind.CheckSource && j.TargetId == _page.Id && j.Trigger == TriggerType.Webhook);
    }

    [Fact]
    public async Task Logs_NeverHoldTheSecret()
    {
        var hook = await CreateHook(_page);
        var secret = hook.GetProperty("secret").GetString()!;
        var path = HookPath(hook);

        await Post(new Uri(hook.GetProperty("urlWithToken").GetString()!).AbsolutePath, "body-canary");
        await Post(path, "body-canary", new() { ["Authorization"] = $"Bearer {secret}" });
        await Post(path, "body-canary", new() { ["Authorization"] = "Bearer wrong-canary" });

        var hookId = path[HookEndpoints.HookPathPrefix.Length..];
        var prefix = hookId[..6];
        _logs.Messages.Should().Contain(m => m.Contains(prefix));
        _logs.Messages.Should().NotContain(m => m.Contains(secret) || m.Contains("body-canary") || m.Contains("wrong-canary")
                                                || m.Contains(hookId));
    }

    // ---- Member routes ----

    [Fact]
    public async Task AMember_CreatesReadsUpdatesAndDeletesAHook()
    {
        var client = As(_member);
        (await client.GetAsync($"{SourcePath(_page)}/hook")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var created = await CreateHook(_page);
        var url = created.GetProperty("url").GetString()!;
        var secret = created.GetProperty("secret").GetString()!;
        url.Should().MatchRegex($"^{PublicUrl}/api/hooks/s/[A-Za-z0-9_-]{{22}}$");
        secret.Should().MatchRegex("^[A-Za-z0-9_-]{43}$");
        created.GetProperty("urlWithToken").GetString().Should().Be($"{url}/{secret}");
        created.GetProperty("instructions").GetString().Should().Be("header");
        created.GetProperty("mode").GetString().Should().Be("Token");
        _hooks.Hooks[_page.Id].SecretCiphertext.Should().NotContain(secret, "the secret is stored encrypted");

        var read = await client.GetFromJsonAsync<JsonElement>($"{SourcePath(_page)}/hook");
        read.GetProperty("secret").GetString().Should().Be(secret);

        var updated = await client.PutAsJsonAsync($"{SourcePath(_page)}/hook", new { mode = "Token", enabled = false });
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await updated.Content.ReadFromJsonAsync<JsonElement>();
        (body.GetProperty("url").GetString(), body.GetProperty("secret").GetString(), body.GetProperty("enabled").GetBoolean())
            .Should().Be((url, secret, false));

        var listed = await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{_acme.Slug}/projects/{_roadmap.Id}/sources");
        var summaries = listed.EnumerateArray().ToDictionary(s => s.GetProperty("id").GetGuid(), s => s.GetProperty("hook"));
        summaries[_page.Id].GetProperty("mode").GetString().Should().Be("Token");
        summaries[_page.Id].GetProperty("enabled").GetBoolean().Should().BeFalse();
        summaries[_page.Id].TryGetProperty("secret", out _).Should().BeFalse();
        summaries[_page.Id].TryGetProperty("url", out _).Should().BeFalse();
        summaries[_repo.Id].ValueKind.Should().Be(JsonValueKind.Null);

        (await client.DeleteAsync($"{SourcePath(_page)}/hook")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync($"{SourcePath(_page)}/hook")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"{SourcePath(_page)}/hook")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await (await Post(new Uri(created.GetProperty("urlWithToken").GetString()!).AbsolutePath)).AssertPlainAsync(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ViewersAndOtherWorkspaces_CantReachHooks()
    {
        await CreateHook(_page);

        foreach (var (user, status) in new[] { (_viewer, HttpStatusCode.Forbidden), (_outsider, HttpStatusCode.NotFound) })
        {
            var client = As(user);
            (await client.GetAsync($"{SourcePath(_page)}/hook")).StatusCode.Should().Be(status);
            (await client.PutAsJsonAsync($"{SourcePath(_page)}/hook", new { mode = "Token" })).StatusCode.Should().Be(status);
            (await client.PostAsync($"{SourcePath(_page)}/hook/rotate", null)).StatusCode.Should().Be(status);
            (await client.DeleteAsync($"{SourcePath(_page)}/hook")).StatusCode.Should().Be(status);
            (await client.PostAsync($"{SourcePath(_page)}/check", null)).StatusCode.Should().Be(status);
        }
        var otherProject = $"/api/workspaces/{_acme.Slug}/projects/{Guid.NewGuid()}/sources/{_page.Id}/hook";
        (await As(_member).GetAsync(otherProject)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task APlanWithoutHooks_Is402()
    {
        TestWorkspaces.SetPlan(_acme, TestWorkspaces.Without(EntitlementKeys.Features.SourceHooks));

        var response = await As(_member).PutAsJsonAsync($"{SourcePath(_page)}/hook", new { mode = "Token" });

        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("feature-not-included");
    }

    [Theory]
    [InlineData("GitHub")]
    [InlineData("Jira")]
    [InlineData("Linear")]
    public async Task AModeTheConnectorDoesntTake_Is422(string mode)
    {
        var body = mode == "Linear" ? (object)new { mode, providerSecret = "lin_wh_x" } : new { mode };
        var response = await As(_member).PutAsJsonAsync($"{SourcePath(_page)}/hook", body);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("hook-mode-not-allowed");
    }

    [Theory]
    [InlineData(ConnectorType.Manual)]
    [InlineData(ConnectorType.StaticDoc)]
    [InlineData(ConnectorType.InboundEmail)]
    public async Task ASourceThatOnlyChangesInsideArxtic_HasNoHook(ConnectorType type)
    {
        var note = new Source(_roadmap.Id, type, "Notes", "{}");
        _sources.Sources.Add(note);

        var response = await As(_member).PutAsJsonAsync($"{SourcePath(note)}/hook", new { mode = "Token" });

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("hook-mode-not-allowed");
        _hooks.Hooks.Should().BeEmpty();
    }

    [Fact]
    public async Task AProviderSecretOutsideLinearMode_Is400() =>
        (await As(_member).PutAsJsonAsync($"{SourcePath(_page)}/hook", new { mode = "Token", providerSecret = "x" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

    [Fact]
    public async Task CheckNow_AsksForAManualCheck()
    {
        var response = await As(_member).PostAsync($"{SourcePath(_page)}/check", null);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("outcome").GetString().Should().Be("Queued");
        body.GetProperty("jobId").GetGuid().Should().NotBeEmpty();
        _checks.Requests.Should().Equal((_page.Id, TriggerType.Manual, (Guid?)_member.Id));
    }

    [Fact]
    public async Task TheConfig_SaysHooksAreOn()
    {
        var config = await _factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/config");

        config.GetProperty("settings").GetProperty("hooks").GetBoolean().Should().BeTrue();
    }

    /// <summary>Every log message, formatted.</summary>
    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose() { }

        private sealed class Logger(CapturedLogs logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                logs.Messages.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
        }
    }
}

internal static class ServiceExtensions
{
    public static T As<T>(this object value) where T : class => (T)value;
}
