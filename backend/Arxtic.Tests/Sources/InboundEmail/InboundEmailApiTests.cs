using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Connectors.InboundEmail;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arxtic.Tests.Sources.InboundEmail;

/// <summary>
/// Inbound email through the real API (CONTRACTS C40), in OIDC mode, so a bearer secret on the anonymous route meets
/// the JWT handler first. Each format's proof, right and wrong; every way a message is dropped, with the same empty 200
/// as a stored one; addresses for new sources, shown to editors only, and rotation; inbound email off by default.
/// </summary>
public sealed class InboundEmailApiTests : IAsyncLifetime
{
    private const string Route = "/api/hooks/email";
    private const string Secret = "inbound-secret-0123456789";
    private const string SigningKey = "mailgun-signing-key-0123";
    private const string Topic = "arn:aws:sns:us-east-1:123456789012:arxtic-inbound";

    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemorySourceHookStore _deliveries = new();
    private readonly InMemoryInboundEmailStore _store = new();
    private readonly FakeSourceCheckRequests _checks = new();
    private readonly FakeSnsClient _sns = new();
    private readonly CapturedLogs _logs = new();
    private readonly RecordingParser _parser = new(new InboundMailParser());
    private readonly CountingConversions _conversions = new();
    private readonly User _member = new("user|max", "Max", "max@example.com");
    private readonly User _viewer = new("user|vera", "Vera", "vera@example.com");
    private ArxticApiFactory _factory = null!;
    private Workspace _acme = null!;
    private Project _roadmap = null!;

    private Dictionary<string, string?> Settings { get; } = new()
    {
        ["App:PublicUrl"] = "https://arxtic.example.org",
        ["Sources:InboundEmail:AddressTemplate"] = "arxtic+{token}@example.org",
        ["Sources:InboundEmail:Format"] = "mime",
        ["Sources:InboundEmail:Secret"] = Secret
    };

    public Task InitializeAsync()
    {
        _store.HasDelivery = (provider, key) => _deliveries.Deliveries.Contains((provider, key));
        _store.ForgetDelivery = (provider, key) => _deliveries.Deliveries.Remove((provider, key));
        _factory = Factory();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private ArxticApiFactory Factory(Action<Dictionary<string, string?>>? settings = null)
    {
        settings?.Invoke(Settings);
        var factory = new ArxticApiFactory(
            Settings,
            services =>
            {
                services.AddTransient<IStartupFilter, TestRemoteIpStartupFilter>();
                services.AddSingleton<IProjectRepository>(_projects);
                services.AddSingleton<ISourceRepository>(_sources);
                services.AddSingleton<ISourceSnapshotRepository>(new InMemorySourceSnapshotRepository());
                services.AddSingleton<IDocumentRepository>(new InMemoryDocumentRepository());
                services.AddSingleton<IDocumentSharingRepository>(new InMemoryDocumentSharingRepository());
                services.AddInMemoryLiveSections();
                services.AddSingleton<ISourceHookStore>(_deliveries);
                services.AddSingleton<IInboundEmailStore>(_store);
                services.AddSingleton<ISnsClient>(_sns);
                services.AddSingleton<ILoggerProvider>(_logs);
                services.Replace(ServiceDescriptor.Singleton<ISourceCheckRequests>(_checks));
                services.Replace(ServiceDescriptor.Singleton<IInboundMailParser>(_parser));
                services.Replace(ServiceDescriptor.Singleton<IInboundHtml>(_conversions));
                services.Replace(ServiceDescriptor.Singleton<IDocumentParser>(_conversions));
            });
        factory.Users.Users.AddRange([_member, _viewer]);
        _acme = factory.Workspaces.AddTeam("Acme", _member.Id);
        factory.Workspaces.AddMember(_acme, _viewer, WorkspaceRole.Viewer);
        _roadmap = new Project("Roadmap", _acme.Id, _member.Id);
        _projects.Projects.Clear();
        _projects.Projects.Add(_roadmap);
        return factory;
    }

    private async Task Restart(Action<Dictionary<string, string?>> settings)
    {
        await _factory.DisposeAsync();
        _factory = Factory(settings);
    }

    private HttpClient As(User user) => OidcTestTokens.Client(_factory, OidcTestTokens.Token(user.Sub, name: user.Name));

    private string SourcesPath => $"/api/workspaces/{_acme.Slug}/projects/{_roadmap.Id}/sources";

    /// <summary>Creates an InboundEmail source through the API; returns it and its address.</summary>
    private async Task<(Guid Id, string Address)> CreateSource(string? config = null)
    {
        var response = await As(_member).PostAsJsonAsync(SourcesPath, new { connectorType = "InboundEmail", name = "Inbox", connectionConfig = config });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var source = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (source.GetProperty("id").GetGuid(), source.GetProperty("inboundAddress").GetString()!);
    }

    private static string Mime(string to, string subject = "Quarterly numbers", string? messageId = null, string from = "\"Ada Lovelace\" <ada@example.org>",
        string body = "Revenue grew 12% this quarter.", string? extraHeaders = null, string contentType = "text/plain; charset=utf-8") =>
        $"From: {from}\r\nTo: {to}\r\nSubject: {subject}\r\nDate: Tue, 01 Dec 2026 09:30:00 +0000\r\n" +
        $"Message-ID: <{messageId ?? Guid.NewGuid().ToString("N")}@example.org>\r\n{extraHeaders}MIME-Version: 1.0\r\n" +
        $"Content-Type: {contentType}\r\n\r\n{body}\r\n";

    private Task<HttpResponseMessage> Post(HttpContent content, Dictionary<string, string>? headers = null, string ip = "203.0.113.9")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Route) { Content = content };
        request.Headers.Add(TestRemoteIpStartupFilter.Header, ip);
        foreach (var (name, value) in headers ?? [])
            request.Headers.TryAddWithoutValidation(name, value);
        return _factory.CreateClient().SendAsync(request);
    }

    private Task<HttpResponseMessage> PostMime(string raw, string? secret = Secret, string ip = "203.0.113.9")
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(raw));
        content.Headers.ContentType = new MediaTypeHeaderValue("message/rfc822");
        return Post(content, secret is null ? null : new() { ["Authorization"] = $"Bearer {secret}" }, ip);
    }

    private List<InboundMessage> MessagesOf(Guid sourceId) => _store.Messages.Where(m => m.SourceId == sourceId).ToList();

    // ---- Off by default ----

    [Fact]
    public async Task Off_TheRouteIsAbsent_TheConnectorUnavailable_AndNoSourceCanBeMade()
    {
        await Restart(s =>
        {
            s.Remove("Sources:InboundEmail:Format");
            s.Remove("Sources:InboundEmail:AddressTemplate");
            s.Remove("Sources:InboundEmail:Secret");
        });

        await (await PostMime(Mime("anyone@example.org"))).AssertPlainAsync(HttpStatusCode.NotFound);
        var config = await _factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/config");
        config.GetProperty("settings").GetProperty("connectors").GetProperty("available").EnumerateArray()
            .Select(t => t.GetString()).Should().NotContain("InboundEmail");
        var catalog = await As(_member).GetFromJsonAsync<JsonElement>("/api/connectors");
        catalog.EnumerateArray().Single(d => d.GetProperty("type").GetString() == "InboundEmail")
            .GetProperty("available").GetBoolean().Should().BeFalse();

        var create = await As(_member).PostAsJsonAsync(SourcesPath, new { connectorType = "InboundEmail", name = "Inbox" });
        create.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString()
            .Should().Be(InboundAddressOnCreate.OffMessage);
        _sources.Sources.Should().BeEmpty();
    }

    [Fact]
    public async Task On_TheCatalogOffersIt_AsAnEmailConnectorWithItems_AndNoHooks()
    {
        var catalog = await As(_member).GetFromJsonAsync<JsonElement>("/api/connectors");
        var entry = catalog.EnumerateArray().Single(d => d.GetProperty("type").GetString() == "InboundEmail");

        entry.GetProperty("available").GetBoolean().Should().BeTrue();
        entry.GetProperty("label").GetString().Should().Be("Email");
        entry.GetProperty("group").GetString().Should().Be("Email");
        entry.GetProperty("listsItems").GetBoolean().Should().BeTrue();
        entry.GetProperty("hookModes").GetArrayLength().Should().Be(0);
        entry.GetProperty("credential").GetString().Should().Be("None");
        entry.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("key").GetString())
            .Should().Equal("allowedSenders", "windowDays", "maxMessages", "attachments");
    }

    // ---- Addresses ----

    [Fact]
    public async Task ANewSource_GetsAnAddress_ThatEditorsSee_AndViewersDont()
    {
        var (id, address) = await CreateSource();

        address.Should().MatchRegex("^arxtic\\+[a-z2-7]{20}@example\\.org$");
        var stored = _store.Addresses[id];
        stored.TokenHash.Should().Be(InboundAddressTemplate.Hash(address[7..27]));
        stored.TokenCiphertext.Should().NotContain(address[7..27], "the token is kept encrypted");

        (await As(_member).GetFromJsonAsync<JsonElement>($"{SourcesPath}/{id}")).GetProperty("inboundAddress").GetString().Should().Be(address);
        (await As(_member).GetFromJsonAsync<JsonElement>(SourcesPath))[0].GetProperty("inboundAddress").GetString().Should().Be(address);
        (await As(_viewer).GetFromJsonAsync<JsonElement>($"{SourcesPath}/{id}")).GetProperty("inboundAddress").ValueKind.Should().Be(JsonValueKind.Null);
        (await As(_viewer).GetFromJsonAsync<JsonElement>(SourcesPath))[0].GetProperty("inboundAddress").ValueKind.Should().Be(JsonValueKind.Null);

        // The workspace's list (the Sources page) shows the same to the same people.
        var everything = $"/api/workspaces/{_acme.Slug}/sources";
        (await As(_member).GetFromJsonAsync<JsonElement>(everything))[0].GetProperty("source").GetProperty("inboundAddress").GetString().Should().Be(address);
        (await As(_viewer).GetFromJsonAsync<JsonElement>(everything))[0].GetProperty("source").GetProperty("inboundAddress").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Rotating_StopsTheOldAddressAtOnce_AndTheNewOneWorks()
    {
        var (id, old) = await CreateSource();

        var response = await As(_member).PostAsync($"{SourcesPath}/{id}/inbound-address/rotate", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rotated = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("inboundAddress").GetString()!;

        rotated.Should().NotBe(old).And.MatchRegex("^arxtic\\+[a-z2-7]{20}@example\\.org$");
        await (await PostMime(Mime(old))).AssertPlainAsync(HttpStatusCode.OK);
        MessagesOf(id).Should().BeEmpty("the old address stopped");
        await (await PostMime(Mime(rotated))).AssertPlainAsync(HttpStatusCode.OK);
        MessagesOf(id).Should().ContainSingle();
        (await As(_member).GetFromJsonAsync<JsonElement>($"{SourcesPath}/{id}")).GetProperty("inboundAddress").GetString().Should().Be(rotated);
    }

    [Fact]
    public async Task Rotating_NeedsEdit_AnInboundSource_AndInboundEmailOn()
    {
        var (id, _) = await CreateSource();
        var page = new Source(_roadmap.Id, ConnectorType.WebPage, "Page", """{"url":"https://example.com"}""");
        _sources.Sources.Add(page);

        (await As(_viewer).PostAsync($"{SourcesPath}/{id}/inbound-address/rotate", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await As(_member).PostAsync($"{SourcesPath}/{page.Id}/inbound-address/rotate", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_member).PostAsync($"{SourcesPath}/{Guid.NewGuid()}/inbound-address/rotate", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // A source whose address went missing gets one by rotating.
        _store.Addresses.Remove(id);
        (await As(_member).PostAsync($"{SourcesPath}/{id}/inbound-address/rotate", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        _store.Addresses.Should().ContainKey(id);

        await Restart(s => s.Remove("Sources:InboundEmail:Format"));
        (await As(_member).PostAsync($"{SourcesPath}/{id}/inbound-address/rotate", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---- The mime format ----

    [Fact]
    public async Task Mime_WithTheBearerSecret_IsStored_AndAsksForACheck_WithA200()
    {
        var (id, address) = await CreateSource();

        var response = await PostMime(Mime(address, messageId: "m1"));

        await response.AssertPlainAsync(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var message = MessagesOf(id).Should().ContainSingle().Subject;
        message.Should().BeEquivalentTo(new { Subject = "Quarterly numbers", SenderName = "Ada Lovelace", BodyMarkdown = "Revenue grew 12% this quarter." });
        message.MessageIdHash.Should().Be(InboundMessageBuilder.MessageIdHash("m1@example.org", ""));
        message.RawBytes.Should().BeGreaterThan(100);
        _checks.Requests.Should().Equal((id, TriggerType.Webhook, (Guid?)null));
    }

    [Fact]
    public async Task Mime_WithoutOrWithAWrongSecret_IsAnEmpty404()
    {
        var (id, address) = await CreateSource();

        await (await PostMime(Mime(address), secret: null)).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await PostMime(Mime(address), secret: "wrong")).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await PostMime(Mime(address), secret: Secret[..^1])).AssertPlainAsync(HttpStatusCode.NotFound);
        var basic = new ByteArrayContent(Encoding.UTF8.GetBytes(Mime(address)));
        await (await Post(basic, new() { ["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"x:{Secret}")) })).AssertPlainAsync(HttpStatusCode.NotFound);
        MessagesOf(id).Should().BeEmpty();
        _checks.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AMessageOverTheCap_Is413_AndOneAtTheCapIsRead()
    {
        var (id, address) = await CreateSource();
        var head = Mime(address, body: "");
        var atCap = head + new string('x', 10 * 1024 * 1024 - Encoding.UTF8.GetByteCount(head));

        await (await PostMime(atCap + "x")).AssertPlainAsync(HttpStatusCode.RequestEntityTooLarge);
        MessagesOf(id).Should().BeEmpty();
        await (await PostMime(atCap)).AssertPlainAsync(HttpStatusCode.OK);
        MessagesOf(id).Should().ContainSingle().Which.BodyMarkdown.Should().EndWith(InboundMessageBuilder.BodyCutMarker);
    }

    // ---- Drops: the same empty 200, nothing stored, no check ----

    [Fact]
    public async Task UnknownAddresses_SpamAndUnreadableDeliveries_AreAcceptedThenDropped()
    {
        var (id, address) = await CreateSource();
        var page = new Source(_roadmap.Id, ConnectorType.WebPage, "Page", """{"url":"https://example.com"}""");
        _sources.Sources.Add(page);
        const string pageToken = "zzzzzzzzzzzzzzzzzzzz";
        _store.Addresses[page.Id] = new InboundAddress(page.Id, InboundAddressTemplate.Hash(pageToken), "v1.x", DateTime.UtcNow);

        var drops = new[]
        {
            await PostMime(Mime("arxtic+aaaaaaaaaaaaaaaaaaaa@example.org")),
            await PostMime(Mime("someone@example.org")),
            await PostMime(Mime($"arxtic+{pageToken}@example.org")),
            await PostMime(Mime(address, extraHeaders: "X-Spam-Status: Yes, score=11.2\r\n")),
            await PostMime(""),
        };

        foreach (var response in drops)
            await response.AssertPlainAsync(HttpStatusCode.OK);
        _store.Messages.Should().BeEmpty();
        _checks.Requests.Should().BeEmpty();
        MessagesOf(id).Should().BeEmpty();
    }

    [Fact]
    public async Task SendersOutsideAllowedSenders_AreDropped()
    {
        var (id, address) = await CreateSource("""{"allowedSenders":["ada@example.org","@example.net"]}""");

        await (await PostMime(Mime(address, from: "mallory@example.org"))).AssertPlainAsync(HttpStatusCode.OK);
        await (await PostMime(Mime(address, from: "Ada <ADA@example.org>"))).AssertPlainAsync(HttpStatusCode.OK);
        await (await PostMime(Mime(address, from: "bob@example.net"))).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(id).Should().HaveCount(2);
    }

    [Fact]
    public async Task ARepeatedMessageId_IsStoredOnce_AndAsksForOneCheck()
    {
        var (id, address) = await CreateSource();

        await (await PostMime(Mime(address, messageId: "same"))).AssertPlainAsync(HttpStatusCode.OK);
        await (await PostMime(Mime(address, messageId: "same", subject: "Changed"))).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(id).Should().ContainSingle().Which.Subject.Should().Be("Quarterly numbers");
        _checks.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task PastTheDailyCap_MessagesAreDropped()
    {
        await Restart(s => s["Sources:InboundEmail:MaxMessagesPerSourcePerDay"] = "2");
        var (id, address) = await CreateSource();

        for (var i = 0; i < 3; i++)
            await (await PostMime(Mime(address))).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(id).Should().HaveCount(2);
        _checks.Requests.Should().HaveCount(2);
    }

    /// <summary>An HTML message with a PDF attached; without <paramref name="messageId"/>, it has no Message-ID.</summary>
    private static string WithPdf(string to, string? messageId)
    {
        var pdf = Convert.ToBase64String(Arxtic.Tests.Connectors.DocumentParserTests.Pdf(2), Base64FormattingOptions.InsertLineBreaks);
        return $"From: Ada <ada@example.org>\r\nTo: {to}\r\nSubject: Report\r\n" + (messageId is null ? "" : $"Message-ID: <{messageId}@example.org>\r\n") +
               "MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"x\"\r\n\r\n" +
               "--x\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>The <b>report</b> is attached.</p>\r\n" +
               "--x\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment; filename=\"report.pdf\"\r\n" +
               $"Content-Transfer-Encoding: base64\r\n\r\n{pdf}\r\n--x--\r\n";
    }

    [Fact]
    public async Task ARepeatedMessage_IsKnownBeforeItsHtmlOrPdfIsRead()
    {
        var (id, address) = await CreateSource();

        await (await PostMime(WithPdf(address, "report-1"))).AssertPlainAsync(HttpStatusCode.OK);
        MessagesOf(id).Should().ContainSingle().Which.Attachments.Should().ContainSingle().Which.Text.Should().Contain("Page 2 line 0");
        (_conversions.Html, _conversions.Documents).Should().Be((1, 1));

        await (await PostMime(WithPdf(address, "report-1"))).AssertPlainAsync(HttpStatusCode.OK);
        (_conversions.Html, _conversions.Documents).Should().Be((1, 1), "its Message-ID is known before anything is converted");

        // Without a Message-ID, the body is what a repeat is known by: it's converted, but the PDF isn't read again.
        await (await PostMime(WithPdf(address, null))).AssertPlainAsync(HttpStatusCode.OK);
        await (await PostMime(WithPdf(address, null))).AssertPlainAsync(HttpStatusCode.OK);
        (_conversions.Html, _conversions.Documents).Should().Be((3, 2));
        MessagesOf(id).Should().HaveCount(2);
    }

    [Fact]
    public async Task PastTheDailyCap_NothingIsConverted()
    {
        await Restart(s => s["Sources:InboundEmail:MaxMessagesPerSourcePerDay"] = "1");
        var (id, address) = await CreateSource();

        await (await PostMime(WithPdf(address, "report-1"))).AssertPlainAsync(HttpStatusCode.OK);
        await (await PostMime(WithPdf(address, "report-2"))).AssertPlainAsync(HttpStatusCode.OK);
        await (await PostMime(WithPdf(address, null))).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(id).Should().ContainSingle();
        (_conversions.Html, _conversions.Documents).Should().Be((1, 1));
    }

    [Fact]
    public async Task ADeletedWorkspace_OrAPlanWithoutArxtic_ReceivesNothing_ButNoSourceHooksFeatureIsNeeded()
    {
        var (id, address) = await CreateSource();

        TestWorkspaces.SetPlan(_acme, TestWorkspaces.Without(EntitlementKeys.Features.SourceHooks));
        await (await PostMime(Mime(address))).AssertPlainAsync(HttpStatusCode.OK);
        MessagesOf(id).Should().ContainSingle("the address is the connector, not a hook");

        TestWorkspaces.SetPlan(_acme, null);
        await (await PostMime(Mime(address))).AssertPlainAsync(HttpStatusCode.OK);
        TestWorkspaces.SetPlan(_acme, TestWorkspaces.Everything);
        _acme.MarkDeleted(DateTime.UtcNow);
        await (await PostMime(Mime(address))).AssertPlainAsync(HttpStatusCode.OK);
        MessagesOf(id).Should().ContainSingle();
    }

    [Fact]
    public async Task OneMessageToTwoSources_IsStoredForEach()
    {
        var (first, a) = await CreateSource();
        var (second, b) = await CreateSource();

        await (await PostMime(Mime($"{a}, Team <{b}>"))).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(first).Should().ContainSingle();
        MessagesOf(second).Should().ContainSingle();
        _checks.Requests.Select(r => r.SourceId).Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    public async Task HostileHtml_IsStoredClean_AndNothingIsFetched()
    {
        var (id, address) = await CreateSource();
        const string html = "<p onclick=\"alert(1)\">Hello <a href=\"javascript:alert(2)\">there</a> " +
                            "<a href=\"https://example.org/x\">link</a></p><img src=\"https://tracker.example.net/p.gif\">" +
                            "<script>alert(3)</script><style>p{}</style><iframe src=\"https://evil.example.net\"></iframe>";
        using var requests = new OutgoingRequests();

        await (await PostMime(Mime(address, body: html, contentType: "text/html; charset=utf-8"))).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(id).Should().ContainSingle().Which.BodyMarkdown.Should().Be("Hello there [link](https://example.org/x)");
        requests.Hosts.Should().NotContain(h => h.EndsWith("example.net"));
    }

    [Fact]
    public async Task Logs_HoldNoAddressSubjectTokenOrSecret()
    {
        var (_, address) = await CreateSource();

        await PostMime(Mime(address, subject: "Very private subject"));
        await PostMime(Mime(address), secret: "wrong-secret-value");

        var logs = string.Join("\n", _logs.Messages);
        logs.Should().Contain("Inbound email (mime): stored").And.Contain("Inbound email (mime): refused");
        logs.Should().NotContain(address).And.NotContain(address[7..27]).And.NotContain("Very private subject")
            .And.NotContain(Secret).And.NotContain("wrong-secret-value").And.NotContain("ada@example.org");
    }

    [Fact]
    public async Task ThePerIpLimit_CoversTheRoute()
    {
        await Restart(s => s["Sources:Hooks:RequestsPerMinutePerIp"] = "2");

        await PostMime(Mime("someone@example.org"), ip: "198.51.100.4");
        await PostMime(Mime("someone@example.org"), ip: "198.51.100.4");
        var limited = await PostMime(Mime("someone@example.org"), ip: "198.51.100.4");

        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.Should().NotBeNull();
    }

    // ---- Postmark ----

    private static string PostmarkJson(string to, string? messageId = null, string spam = "No") => JsonSerializer.Serialize(new
    {
        FromName = "Ada Lovelace", From = "ada@example.org", FromFull = new { Email = "ada@example.org", Name = "Ada Lovelace", MailboxHash = "" },
        To = to, ToFull = new[] { new { Email = to, Name = "", MailboxHash = "" } }, Cc = "", CcFull = Array.Empty<object>(),
        Bcc = "", BccFull = Array.Empty<object>(), OriginalRecipient = to, Subject = "Line\r\nbreak",
        MessageID = "73e6d360-66eb-11e1-8e72-a8904824019b", Date = "Tue, 1 Dec 2026 09:59:58 +0000",
        TextBody = "", HtmlBody = "<p>Revenue grew <b>12%</b>.</p>",
        Headers = new[] { new { Name = "X-Spam-Status", Value = spam }, new { Name = "Message-ID", Value = $"<{messageId ?? Guid.NewGuid().ToString()}@example.org>" } },
        Attachments = new[] { new { Name = "notes.txt", Content = Convert.ToBase64String("The board meets on Friday."u8.ToArray()), ContentType = "text/plain", ContentLength = 26 } }
    });

    private Task<HttpResponseMessage> PostPostmark(string json, string password) =>
        Post(new StringContent(json, Encoding.UTF8, "application/json"),
            new() { ["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"postmark:{password}")) });

    [Fact]
    public async Task Postmark_WithBasicAuth_IsStored_WithItsHtmlAndAttachment_AndAWrongPasswordIs404()
    {
        await Restart(s => s["Sources:InboundEmail:Format"] = "postmark");
        var (id, address) = await CreateSource();

        await (await PostPostmark(PostmarkJson(address), "wrong")).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await PostPostmark(PostmarkJson(address, spam: "Yes"), Secret)).AssertPlainAsync(HttpStatusCode.OK);
        MessagesOf(id).Should().BeEmpty("Postmark's spam verdict drops it");
        await (await PostPostmark(PostmarkJson(address), Secret)).AssertPlainAsync(HttpStatusCode.OK);

        var message = MessagesOf(id).Should().ContainSingle().Subject;
        message.Subject.Should().Be("Line break");
        message.BodyMarkdown.Should().Be("Revenue grew **12%**.");
        message.Attachments.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Name = "notes.txt", Text = "The board meets on Friday." });
        // The mime format's proof isn't Postmark's.
        await (await PostMime(Mime(address))).AssertPlainAsync(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Postmark_TheFixture_IsRead()
    {
        await Restart(s => s["Sources:InboundEmail:Format"] = "postmark");
        var (id, address) = await CreateSource();
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "mail", "postmark-inbound.json"))
            .Replace("abcdefghijklmnopqrst@in.example.org", address);

        await (await PostPostmark(fixture, Secret)).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(id).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Subject = "Quarterly numbers", SenderName = "Ada Lovelace", BodyMarkdown = "Revenue grew 12% this quarter.",
            MessageIdHash = InboundMessageBuilder.MessageIdHash("postmark-fixture-1@example.org", "")
        });
    }

    // ---- Mailgun ----

    private Task<HttpResponseMessage> PostMailgun(Dictionary<string, string> fields, (string Name, byte[] Bytes)? file = null)
    {
        if (file is null)
            return Post(new FormUrlEncodedContent(fields));
        var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value), name);
        var content = new ByteArrayContent(file.Value.Bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(content, "attachment-1", file.Value.Name);
        return Post(form);
    }

    private static Dictionary<string, string> MailgunPost(string to, string token, long? timestamp = null, string key = SigningKey,
        string messageId = "mg1", string subject = "Quarterly numbers", string spamFlag = "No")
    {
        var fields = InboundEmailUnitTests.MailgunFields(key, timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), token);
        fields["recipient"] = to;
        fields["sender"] = "bounce@example.org";
        fields["from"] = "Ada Lovelace <ada@example.org>";
        fields["subject"] = subject;
        fields["body-plain"] = "Revenue grew 12% this quarter.";
        fields["message-headers"] = JsonSerializer.Serialize(new[] { new[] { "Message-Id", $"<{messageId}@example.org>" }, new[] { "X-Mailgun-Sflag", spamFlag } });
        return fields;
    }

    [Fact]
    public async Task Mailgun_Signed_IsStored_UrlencodedOrMultipart()
    {
        await Restart(s => { s["Sources:InboundEmail:Format"] = "mailgun"; s["Sources:InboundEmail:MailgunSigningKey"] = SigningKey; });
        var (id, address) = await CreateSource();

        await (await PostMailgun(MailgunPost(address, "t-1", messageId: "mg1"))).AssertPlainAsync(HttpStatusCode.OK);
        await (await PostMailgun(MailgunPost(address, "t-2", messageId: "mg2"), ("people.csv", "name\nAda"u8.ToArray()))).AssertPlainAsync(HttpStatusCode.OK);
        await (await PostMailgun(MailgunPost(address, "t-3", messageId: "mg3", spamFlag: "Yes"))).AssertPlainAsync(HttpStatusCode.OK);

        var messages = MessagesOf(id);
        messages.Should().HaveCount(2, "Mailgun's spam flag drops the third");
        messages.Should().OnlyContain(m => m.SenderName == "Ada Lovelace" && m.BodyMarkdown == "Revenue grew 12% this quarter.");
        messages[1].Attachments.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Name = "people.csv", Text = "| name |\n| --- |\n| Ada |" });
    }

    [Fact]
    public async Task Mailgun_AWrongOrStaleSignature_Is404_AndAReplayedToken_CarriesNothing()
    {
        await Restart(s => { s["Sources:InboundEmail:Format"] = "mailgun"; s["Sources:InboundEmail:MailgunSigningKey"] = SigningKey; });
        var (id, address) = await CreateSource();

        await (await PostMailgun(MailgunPost(address, "t-1", key: "another-key"))).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await PostMailgun(MailgunPost(address, "t-1", timestamp: DateTimeOffset.UtcNow.AddMinutes(-6).ToUnixTimeSeconds()))).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await Post(new StringContent("not a form", Encoding.UTF8, "text/plain"))).AssertPlainAsync(HttpStatusCode.NotFound);
        MessagesOf(id).Should().BeEmpty();

        await (await PostMailgun(MailgunPost(address, "t-1", messageId: "first"))).AssertPlainAsync(HttpStatusCode.OK);
        // The signature covers only the timestamp and token: a captured pair can't carry another message.
        await (await PostMailgun(MailgunPost(address, "t-1", messageId: "forged", subject: "Forged"))).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(id).Should().ContainSingle().Which.Subject.Should().Be("Quarterly numbers");
        _deliveries.Deliveries.Should().Contain(("mailgun", "t-1"));
    }

    [Fact]
    public async Task Mailgun_WhenStoringFailsOnOurSide_TheTokenIsForgotten_SoTheRetryIsTaken()
    {
        await Restart(s => { s["Sources:InboundEmail:Format"] = "mailgun"; s["Sources:InboundEmail:MailgunSigningKey"] = SigningKey; });
        var (id, address) = await CreateSource();
        _store.FailNextAdd = true;

        (await PostMailgun(MailgunPost(address, "t-retry"))).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        _deliveries.Deliveries.Should().NotContain(("mailgun", "t-retry"));
        await (await PostMailgun(MailgunPost(address, "t-retry"))).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(id).Should().ContainSingle();
    }

    // ---- SES through SNS ----

    private sealed class SnsSigner : IDisposable
    {
        private readonly RSA _key = RSA.Create(2048);

        public SnsSigner() =>
            Pem = new CertificateRequest("CN=sns.us-east-1.amazonaws.com", _key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)).ExportCertificatePem();

        public string Pem { get; }

        /// <summary>A signed SNS message (the string to sign is checked against independent fixtures in the unit tests).</summary>
        public string Sign(SnsMessage message)
        {
            var signature = Convert.ToBase64String(_key.SignData(Encoding.UTF8.GetBytes(message.StringToSign()), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            return JsonSerializer.Serialize(new
            {
                message.Type, message.MessageId, message.TopicArn, message.Subject, message.Message, message.Timestamp,
                SignatureVersion = message.SignatureVersion, Signature = signature, SigningCertURL = message.SigningCertUrl,
                SubscribeURL = message.SubscribeUrl, message.Token
            });
        }

        public void Dispose() => _key.Dispose();
    }

    private static SnsMessage Notification(string to, string? messageId = null, string spam = "PASS", string topic = Topic,
        DateTimeOffset? at = null, string certUrl = "https://sns.us-east-1.amazonaws.com/SimpleNotificationService-1.pem", string? content = null) =>
        new(SnsMessage.Notification, messageId ?? Guid.NewGuid().ToString(), topic, null,
            JsonSerializer.Serialize(new
            {
                notificationType = "Received",
                receipt = new { recipients = new[] { to }, spamVerdict = new { status = spam }, virusVerdict = new { status = "PASS" }, action = new { type = "SNS", topicArn = topic } },
                mail = new { destination = new[] { to } },
                content = content ?? Mime(to, messageId: Guid.NewGuid().ToString("N"))
            }),
            (at ?? DateTimeOffset.UtcNow).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), "2", "", certUrl, null, null);

    private Task<HttpResponseMessage> PostSns(string json) =>
        Post(new StringContent(json, Encoding.UTF8, "text/plain"), new() { ["x-amz-sns-message-type"] = "Notification" });

    [Fact]
    public async Task Ses_ASignedNotificationForTheTopic_IsStored_AndItsMessageIdIsUsedOnce()
    {
        await Restart(s => { s["Sources:InboundEmail:Format"] = "ses"; s["Sources:InboundEmail:SnsTopicArn"] = Topic; });
        using var signer = new SnsSigner();
        _sns.CertificatePem = signer.Pem;
        var (id, address) = await CreateSource();
        var notification = signer.Sign(Notification(address, messageId: "sns-1"));

        await (await PostSns(notification)).AssertPlainAsync(HttpStatusCode.OK);
        await (await PostSns(notification)).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(id).Should().ContainSingle().Which.Subject.Should().Be("Quarterly numbers");
        _checks.Requests.Should().ContainSingle();
        _deliveries.Deliveries.Should().Contain(("ses", "sns-1"));
        _sns.CertificateFetches.Should().OnlyContain(u => u.Host == "sns.us-east-1.amazonaws.com");
    }

    [Fact]
    public async Task Ses_RefusesAnotherTopic_AStaleOrChangedMessage_AndACertificateOffSns_BeforeFetchingIt()
    {
        await Restart(s => { s["Sources:InboundEmail:Format"] = "ses"; s["Sources:InboundEmail:SnsTopicArn"] = Topic; });
        using var signer = new SnsSigner();
        _sns.CertificatePem = signer.Pem;
        var (id, address) = await CreateSource();

        await (await PostSns(signer.Sign(Notification(address, topic: Topic + "-other")))).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await PostSns(signer.Sign(Notification(address, at: DateTimeOffset.UtcNow.AddHours(-2))))).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await PostSns(signer.Sign(Notification(address, certUrl: "https://evil.example.net/SimpleNotificationService-1.pem")))).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await PostSns(signer.Sign(Notification(address, certUrl: "http://sns.us-east-1.amazonaws.com/cert.pem")))).AssertPlainAsync(HttpStatusCode.NotFound);
        // On SNS, but not its certificate file, or in another region than the topic's.
        foreach (var certUrl in new[]
                 {
                     "https://sns.us-east-1.amazonaws.com/cert.pem", "https://sns.us-east-1.amazonaws.com/SimpleNotificationService-1.pem?x=1",
                     "https://sns.us-east-1.amazonaws.com/?Action=Subscribe", "https://sns.eu-west-1.amazonaws.com/SimpleNotificationService-1.pem"
                 })
            await (await PostSns(signer.Sign(Notification(address, certUrl: certUrl)))).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await PostSns(signer.Sign(Notification(address) with { SignatureVersion = "1" }))).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await PostSns("{\"Type\":\"Notification\"}")).AssertPlainAsync(HttpStatusCode.NotFound);
        _sns.CertificateFetches.Should().BeEmpty("the cheap checks come before any fetch");

        var tampered = signer.Sign(Notification(address)).Replace("Revenue grew 12%", "Revenue grew 99%");
        await (await PostSns(tampered)).AssertPlainAsync(HttpStatusCode.NotFound);
        using (var other = new SnsSigner())
            await (await PostSns(other.Sign(Notification(address)))).AssertPlainAsync(HttpStatusCode.NotFound);

        await (await PostSns(signer.Sign(Notification(address, spam: "FAIL")))).AssertPlainAsync(HttpStatusCode.OK);
        MessagesOf(id).Should().BeEmpty();
    }

    [Fact]
    public async Task Ses_ConfirmsASubscriptionToTheTopicOnly_AtAnSnsUrl()
    {
        await Restart(s => { s["Sources:InboundEmail:Format"] = "ses"; s["Sources:InboundEmail:SnsTopicArn"] = Topic; });
        using var signer = new SnsSigner();
        _sns.CertificatePem = signer.Pem;
        SnsMessage Confirmation(string topic = Topic, string url = "https://sns.us-east-1.amazonaws.com/?Action=ConfirmSubscription&Token=abc") =>
            new(SnsMessage.SubscriptionConfirmation, Guid.NewGuid().ToString(), topic, null, "Confirm it.",
                DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), "2", "", "https://sns.us-east-1.amazonaws.com/SimpleNotificationService-1.pem", url, "abc");

        await (await PostSns(signer.Sign(Confirmation(topic: Topic + "-other")))).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await PostSns(signer.Sign(Confirmation(url: "https://evil.example.net/?Action=ConfirmSubscription")))).AssertPlainAsync(HttpStatusCode.NotFound);
        await (await PostSns(signer.Sign(Confirmation(url: "https://sns.eu-west-1.amazonaws.com/?Action=ConfirmSubscription&Token=abc")))).AssertPlainAsync(HttpStatusCode.NotFound);
        _sns.Confirmations.Should().BeEmpty();

        await (await PostSns(signer.Sign(Confirmation()))).AssertPlainAsync(HttpStatusCode.OK);
        _sns.Confirmations.Should().Equal(new Uri("https://sns.us-east-1.amazonaws.com/?Action=ConfirmSubscription&Token=abc"));

        _sns.ConfirmAnswer = false;
        (await PostSns(signer.Sign(Confirmation()))).StatusCode.Should().Be(HttpStatusCode.InternalServerError, "SNS sends it again");
        await (await PostSns(signer.Sign(Confirmation() with { Type = SnsMessage.UnsubscribeConfirmation }))).AssertPlainAsync(HttpStatusCode.OK);
    }

    // ---- Hostile MIME in every format: dropped unread, at once (R6-a finding 1; the parser's own bounds are measured in
    // InboundEmailCorpusTests) ----

    private const int Mib = 1024 * 1024;

    private static string EmptyParts(int bytes)
    {
        var builder = new StringBuilder(bytes + 16);
        while (builder.Length < bytes)
            builder.Append("--b\r\n\r\n\r\n");
        return builder.Append("--b--\r\n").ToString();
    }

    [Fact]
    public async Task Mime_TenMibOfEmptyParts_IsAccepted_AndDroppedUnread()
    {
        var (id, address) = await CreateSource();
        var bomb = Mime(address, contentType: "multipart/mixed; boundary=b", body: EmptyParts(10 * Mib - 4096));

        await (await PostMime(bomb)).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(id).Should().BeEmpty();
        _logs.Messages.Should().Contain(m => m.Contains("Inbound email (mime): unreadable"));
    }

    [Fact]
    public async Task Mailgun_TenMibOfParts_IsRefusedUnparsedWithoutTheProof_AndDroppedWithIt()
    {
        await Restart(s => { s["Sources:InboundEmail:Format"] = "mailgun"; s["Sources:InboundEmail:MailgunSigningKey"] = SigningKey; });
        var (id, address) = await CreateSource();
        Task<HttpResponseMessage> PostBomb(Dictionary<string, string> fields)
        {
            var proof = string.Concat(fields.Select(f => $"--b\r\nContent-Disposition: form-data; name=\"{f.Key}\"\r\n\r\n{f.Value}\r\n"));
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(EmptyParts(10 * Mib - 4096).Replace("--b--\r\n", proof + "--b--\r\n")));
            content.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=b");
            return Post(content);
        }

        _parser.Calls.Clear();
        await (await PostBomb(new() { ["recipient"] = address })).AssertPlainAsync(HttpStatusCode.NotFound);
        _parser.Calls.Should().Equal(new[] { "ReadMailgunProof" }, "nothing but the proof is read before it holds");

        _parser.Calls.Clear();
        var signed = InboundEmailUnitTests.MailgunFields(SigningKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "t-bomb");
        await (await PostBomb(signed)).AssertPlainAsync(HttpStatusCode.OK);
        _parser.Calls.Should().Equal("ReadMailgunProof", "ParseMailgun");
        MessagesOf(id).Should().BeEmpty();
        _deliveries.Deliveries.Should().Contain(("mailgun", "t-bomb"), "a verified delivery that can't be read is dropped, not retried");
    }

    [Fact]
    public async Task Postmark_ThousandsOfAttachments_AndAForwardedEmlFullOfParts_AreBounded()
    {
        await Restart(s => s["Sources:InboundEmail:Format"] = "postmark");
        var (id, address) = await CreateSource();
        var eml = Encoding.ASCII.GetBytes("From: ada@example.org\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n" + EmptyParts(4 * Mib));
        var attachments = new List<object> { new { Name = "bomb.eml", Content = Convert.ToBase64String(eml), ContentType = "message/rfc822" } };
        attachments.AddRange(Enumerable.Range(0, 60_000).Select(i => new { Name = $"{i}.txt", Content = "", ContentType = "text/plain" }));
        var json = JsonSerializer.Serialize(new
        {
            From = "ada@example.org", To = address, OriginalRecipient = address, Subject = "Bomb", MessageID = "bomb-1", TextBody = "See attached.",
            Attachments = attachments
        });
        Encoding.UTF8.GetByteCount(json).Should().BeLessThan(10 * Mib);

        await (await PostPostmark(json, Secret)).AssertPlainAsync(HttpStatusCode.OK);

        var message = MessagesOf(id).Should().ContainSingle().Subject;
        message.BodyMarkdown.Should().Be("See attached.");
        message.Attachments.Should().HaveCount(5);
        message.Attachments[0].Should().BeEquivalentTo(new { Name = "bomb.eml", Text = (string?)null }, "its parse stopped at the part cap");
    }

    [Fact]
    public async Task Ses_ANotificationFullOfParts_IsAccepted_AndDroppedUnread()
    {
        await Restart(s => { s["Sources:InboundEmail:Format"] = "ses"; s["Sources:InboundEmail:SnsTopicArn"] = Topic; });
        using var signer = new SnsSigner();
        _sns.CertificatePem = signer.Pem;
        var (id, address) = await CreateSource();
        var bomb = Mime(address, contentType: "multipart/mixed; boundary=b", body: EmptyParts(2 * Mib));

        await (await PostSns(signer.Sign(Notification(address, messageId: "sns-bomb", content: bomb)))).AssertPlainAsync(HttpStatusCode.OK);

        MessagesOf(id).Should().BeEmpty();
        _deliveries.Deliveries.Should().Contain(("ses", "sns-bomb"));
        _logs.Messages.Should().Contain(m => m.Contains("Inbound email (ses): unreadable"));
    }

    /// <summary>The real HTML converter and document parser, counting their conversions.</summary>
    private sealed class CountingConversions : IInboundHtml, IDocumentParser
    {
        private readonly InboundHtml _html = new(new InboundHtmlGate());
        private readonly DocumentParser _documents = new(NullLogger<DocumentParser>.Instance);
        private int _htmlCalls, _documentCalls;

        public int Html => _htmlCalls;
        public int Documents => _documentCalls;

        public Task<string> ToMarkdownAsync(string html, CancellationToken ct)
        {
            Interlocked.Increment(ref _htmlCalls);
            return _html.ToMarkdownAsync(html, ct);
        }

        public Task<DocumentParseResult> ParseAsync(Stream stream, string fileName, string? contentType, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _documentCalls);
            return _documents.ParseAsync(stream, fileName, contentType, cancellationToken);
        }

        public bool IsSupported(string fileName) => _documents.IsSupported(fileName);
    }

    /// <summary>The real parser, recording which of its methods the route called.</summary>
    private sealed class RecordingParser(IInboundMailParser inner) : IInboundMailParser
    {
        public ConcurrentQueue<string> Calls { get; } = new();

        public InboundMail ParseMime(ReadOnlyMemory<byte> message, int maxAttachmentBytes)
        {
            Calls.Enqueue(nameof(ParseMime));
            return inner.ParseMime(message, maxAttachmentBytes);
        }

        public InboundMail ParsePostmark(ReadOnlyMemory<byte> json, int maxAttachmentBytes)
        {
            Calls.Enqueue(nameof(ParsePostmark));
            return inner.ParsePostmark(json, maxAttachmentBytes);
        }

        public IReadOnlyDictionary<string, string> ReadMailgunProof(ReadOnlyMemory<byte> body, string? contentType)
        {
            Calls.Enqueue(nameof(ReadMailgunProof));
            return inner.ReadMailgunProof(body, contentType);
        }

        public MailgunPost ParseMailgun(ReadOnlyMemory<byte> body, string? contentType, int maxAttachmentBytes)
        {
            Calls.Enqueue(nameof(ParseMailgun));
            return inner.ParseMailgun(body, contentType, maxAttachmentBytes);
        }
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
