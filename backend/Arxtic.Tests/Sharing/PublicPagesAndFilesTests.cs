using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.PublicPages;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.SignIn;
using Jagveer.Platform.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static Arxtic.Tests.Sharing.SharingHarness;

namespace Arxtic.Tests.Sharing;

/// <summary>
/// Public pages (CONTRACTS C21) and files outside a workspace (C22): publishing, every 404, the ETag and its 304, the
/// headers, the per-address limit, a canary leak check of the JSON, the image route; signed URLs (tampered, expired,
/// wrong purpose), the guest file route, the sign routes, HTML exports with signed images, and the signing secret's
/// startup rules.
/// </summary>
public sealed class PublicPagesAndFilesTests : IAsyncLifetime
{
    private SharingHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new SharingHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    // ---- publishing (C16.3) ----

    [Fact]
    public async Task OwnersAndAdminsPublish_WithThePlansFeature_OutsideTheTrash()
    {
        var page = await JsonAsync(await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { showCitations = true }),
            HttpStatusCode.OK);
        page.GetProperty("url").GetString().Should().StartWith("https://arxtic.example.com/p/");
        page.GetProperty("showCitations").GetBoolean().Should().BeTrue();
        page.GetProperty("indexable").GetBoolean().Should().BeFalse();
        page.GetProperty("expiresAt").ValueKind.Should().Be(JsonValueKind.Null);

        (await _h.As(_h.Admin).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { showCitations = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK, "an Admin changes it; same page");
        _h.Sharing.Links.Should().ContainSingle(l => l.Kind == LinkKind.Public && l.SettingsVersion == 2);
        (await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Member).DeleteAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Viewer).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var sharing = await _h.As(_h.Owner).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}/sharing"));
        sharing.GetProperty("publicPage").GetProperty("url").GetString().Should().Be(page.GetProperty("url").GetString());

        TestWorkspaces.SetPlan(_h.Acme, TestWorkspaces.Without(EntitlementKeys.Features.PublicPages));
        var refused = await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { });
        (refused.StatusCode, await ProblemTypeAsync(refused)).Should().Be((HttpStatusCode.PaymentRequired, "feature-not-included"));
        TestWorkspaces.SetPlan(_h.Acme, TestWorkspaces.Everything);

        var tooLong = await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { expiresAt = DateTimeOffset.UtcNow.AddDays(400) });
        (tooLong.StatusCode, await ProblemTypeAsync(tooLong)).Should().Be((HttpStatusCode.UnprocessableEntity, "invalid-expiry"));

        _h.Doc.MoveToTrash(DateTime.UtcNow);
        var trashed = await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { });
        (trashed.StatusCode, await ProblemTypeAsync(trashed)).Should().Be((HttpStatusCode.Conflict, "document-in-trash"));
        (await _h.As(_h.Owner).DeleteAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"))).StatusCode.Should().Be(HttpStatusCode.NoContent,
            "unpublishing works in the trash");
    }

    [Fact]
    public async Task Config_SaysThisServerServesPublicPages()
    {
        (await _h.Anonymous().GetFromJsonAsync<JsonElement>("/api/config")).GetProperty("customization").GetProperty("features")
            .GetProperty("publicPages").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task InstanceSwitchClosesExistingPublicPagesAndFilesButAllowsRevocation()
    {
        await using var h = new SharingHarness(new()
        {
            ["Features:publicPages"] = "false",
            ["Features:apiKeys"] = "false"
        });
        (await h.As(h.Owner).PostAsJsonAsync(h.Url("api-keys"), new { name = "Denied" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var page = NewLink.PublicPage(h.Doc, showCitations: false, showWaiting: false, null, h.Owner.Id, h.Clock.GetUtcNow().UtcDateTime);
        await h.Sharing.AddLinkAsync(page);
        var path = h.Url($"documents/{h.Doc.Id}/public-page");
        var publicPath = $"/api/public/{InMemoryDocumentSharingRepository.Token(page)}";
        var reader = h.Anonymous();
        (await reader.GetAsync(publicPath)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await reader.GetAsync($"{publicPath}/files/{Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        h.Collab.Calls.Should().BeEmpty();
        var sharing = await h.As(h.Owner).GetFromJsonAsync<JsonElement>(h.Url($"documents/{h.Doc.Id}/sharing"));
        sharing.GetProperty("publicPage").GetProperty("url").ValueKind.Should().Be(JsonValueKind.Null);
        (await h.As(h.Owner).PutAsJsonAsync(path, new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.As(h.Owner).DeleteAsync(path)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        page.IsActiveAt(h.Clock.GetUtcNow().UtcDateTime).Should().BeFalse();
    }

    // ---- reading a public page (C21) ----

    [Fact]
    public async Task APublicPage_IsReadSignedOut_WithItsHeaders_AndA304WhileUnchanged()
    {
        var token = await PublishAsync();
        var reader = _h.Anonymous();

        var response = await reader.GetAsync($"/api/public/{token}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var etag = response.Headers.ETag!.Tag;
        etag.Should().MatchRegex("^\"render-1\\.1\\.[0-9a-f]{16}\"$", "the render hash, the page's settings version and what stands around the content");
        response.Headers.CacheControl!.NoCache.Should().BeTrue();
        response.Headers.CacheControl.NoStore.Should().BeFalse();
        response.Headers.GetValues("Referrer-Policy").Should().Equal("no-referrer");
        response.Headers.GetValues("X-Robots-Tag").Should().Equal("noindex, nofollow");
        var page = await response.Content.ReadFromJsonAsync<JsonElement>();
        page.GetProperty("title").GetString().Should().Be("Competitor brief");
        page.GetProperty("pollSeconds").GetInt32().Should().Be(30);
        page.GetProperty("citations").ValueKind.Should().Be(JsonValueKind.Null, "the footer is off by default");
        page.GetProperty("content").GetProperty("type").GetString().Should().Be("doc");

        using var again = new HttpRequestMessage(HttpMethod.Get, $"/api/public/{token}");
        again.Headers.TryAddWithoutValidation("If-None-Match", etag);
        var notModified = await reader.SendAsync(again);
        notModified.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await notModified.Content.ReadAsStringAsync()).Should().BeEmpty();
        notModified.Headers.ETag!.Tag.Should().Be(etag);
        _h.Collab.Calls.Count(c => c.StartsWith("render ")).Should().Be(1, "an unchanged stored state is served from the cache");

        // A new pending suggestion doesn't change the render hash; a settings change does change the ETag.
        await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { showCitations = true });
        (await reader.GetAsync($"/api/public/{token}")).Headers.ETag!.Tag.Should().StartWith("\"render-1.2.");

        // A stored change asks the collab service again.
        _h.Documents.Projections[_h.Doc.Id] = (FakeCollabClient.ProjectionOf("Starter is $15") with { StateHash = "hash-2" }, DateTime.UtcNow);
        _h.Collab.Renders[_h.Doc.Id] = new CollabRender(JsonDocument.Parse("""{"type":"doc","content":[]}""").RootElement, "render-2");
        (await reader.GetAsync($"/api/public/{token}")).Headers.ETag!.Tag.Should().StartWith("\"render-2.2.");
    }

    [Fact]
    public async Task EveryPageThatCantBeShown_IsTheSame404()
    {
        var token = await PublishAsync();
        var reader = _h.Anonymous();
        async Task Expect404(string because, string? path = null)
        {
            var response = await reader.GetAsync(path ?? $"/api/public/{token}");
            (response.StatusCode, await ProblemTypeAsync(response)).Should().Be((HttpStatusCode.NotFound, "link-not-found"), because);
        }

        (await reader.GetAsync($"/api/public/{token}")).StatusCode.Should().Be(HttpStatusCode.OK);
        await Expect404("an unknown token", $"/api/public/{SecretTokens.Create("")}");
        await Expect404("not a token", "/api/public/short");
        var signed = _h.Link(_h.Doc, ShareAccess.View);
        await Expect404("a Signed link's token isn't a page", $"/api/public/{InMemoryDocumentSharingRepository.Token(signed)}");

        TestWorkspaces.SetPlan(_h.Acme, TestWorkspaces.Without(EntitlementKeys.Features.PublicPages));
        await Expect404("the plan lost public_pages today");
        TestWorkspaces.SetPlan(_h.Acme, TestWorkspaces.Everything);
        TestWorkspaces.SetPlan(_h.Acme, null);
        await Expect404("the workspace no longer includes Arxtic");
        TestWorkspaces.SetPlan(_h.Acme, TestWorkspaces.Everything);
        _h.Doc.MoveToTrash(DateTime.UtcNow);
        await Expect404("the document is in the trash");
        _h.Doc.RestoreFromTrash(DateTime.UtcNow);
        _h.Acme.MarkDeleted(DateTime.UtcNow);
        await Expect404("the workspace is deleted");
        typeof(Arxtic.Domain.Workspaces.Workspace).GetProperty(nameof(Arxtic.Domain.Workspaces.Workspace.DeletedAtUtc))!.SetValue(_h.Acme, null);
        (await reader.GetAsync($"/api/public/{token}")).StatusCode.Should().Be(HttpStatusCode.OK);

        ExpireAt(_h.Sharing.Links.Single(l => l.Kind == LinkKind.Public), DateTime.UtcNow.AddSeconds(-1));
        await Expect404("the page expired");

        // Publishing again after expiry makes a new URL; unpublishing ends it at once.
        var fresh = await PublishAsync();
        fresh.Should().NotBe(token);
        (await reader.GetAsync($"/api/public/{fresh}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _h.As(_h.Owner).DeleteAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await Expect404("unpublished", $"/api/public/{fresh}");
        (await PublishAsync()).Should().NotBe(fresh, "publishing again makes a new token");
    }

    [Fact]
    public async Task PublicPages_AreLimitedPerAddress()
    {
        await using var h = new SharingHarness(new() { ["Public:RequestsPerMinutePerIp"] = "3" });
        var token = (await JsonAsync(await h.As(h.Owner).PutAsJsonAsync(h.Url($"documents/{h.Doc.Id}/public-page"), new { }), HttpStatusCode.OK))
            .GetProperty("url").GetString()!.Split('/').Last();
        var reader = h.Anonymous();
        for (var i = 0; i < 3; i++)
            (await reader.GetAsync($"/api/public/{token}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var limited = await reader.GetAsync($"/api/public/{token}");

        (limited.StatusCode, await ProblemTypeAsync(limited)).Should().Be((HttpStatusCode.TooManyRequests, "rate-limited"));
        limited.Headers.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task ThePublicJson_HoldsNoCanary()
    {
        const string canary = "CANARY-7f3a";
        _h.Doc.SetBrief($"Internal brief {canary}");
        var author = _h.Factory.Users.Users.Single(u => u.Id == _h.Owner.Id);
        var web = _h.AddSource(ConnectorType.WebPage, "Pricing page");
        typeof(Source).GetProperty(nameof(Source.ConnectionConfig))!.SetValue(web, $$"""{"url":"https://user:{{canary}}@example.com/pricing?ref={{canary}}#{{canary}}"}""");
        var api = _h.AddSource(ConnectorType.Api, "Billing API");
        typeof(Source).GetProperty(nameof(Source.ConnectionConfig))!.SetValue(api, $$$"""{"url":"https://billing.internal/{{{canary}}}","headers":{"Authorization":"{{{canary}}}"}}""");
        var feed = _h.AddSource(ConnectorType.Rss, "Changelog feed");
        typeof(Source).GetProperty(nameof(Source.ConnectionConfig))!.SetValue(feed, """{"feedUrl":"https://example.com/changelog.xml"}""");
        var section = new LiveSection(_h.Doc.Id, _h.Acme.Id, "Pricing", $"Instruction {canary}", LiveSectionMode.KeepCurrent, ChangesMode.AskFirst,
            SectionRhythm.OnChange(), AddPosition.Top, _h.Owner.Id, DateTime.UtcNow, DateTime.UtcNow);
        section.SetInputs([new SectionInputSpec(SectionInputKind.Source, web.Id), new SectionInputSpec(SectionInputKind.Source, api.Id),
            new SectionInputSpec(SectionInputKind.Source, feed.Id)], DateTime.UtcNow);
        _h.Store.Sections.Add(section);
        _h.AddSuggestions(_h.Doc, web, api);
        var token = (await JsonAsync(await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { showCitations = true }),
            HttpStatusCode.OK)).GetProperty("url").GetString()!.Split('/').Last();

        var json = await (await _h.Anonymous().GetAsync($"/api/public/{token}")).Content.ReadAsStringAsync();

        foreach (var secret in new[]
                 {
                     canary, author.Name!, author.Email!, author.Id.ToString(), _h.Acme.Name, _h.Acme.Slug, _h.Acme.Id.ToString(),
                     _h.Doc.Id.ToString(), _h.Roadmap.Id.ToString(), "billing.internal", "Starter is $15", web.Id.ToString()
                 })
            json.Should().NotContain(secret);
        var page = JsonDocument.Parse(json).RootElement;
        page.GetProperty("sections").EnumerateArray().Single().EnumerateObject().Select(p => p.Name).Should().Equal("sectionId", "title", "lastChangedAt", "checkedAt", "underReview");
        page.GetProperty("citations").EnumerateArray().Select(c => (c.GetProperty("name").GetString(), c.GetProperty("url").GetString()))
            .Should().Equal(("Pricing page", "https://example.com/pricing"), ("Billing API", null), ("Changelog feed", "https://example.com/changelog.xml"));
    }

    [Fact]
    public async Task ASection_SaysWhenItsSourcesWereLastRead_AndThatItIsUnderReview_WhenTheWorkspaceChoseSo()
    {
        var pricing = _h.AddSource(ConnectorType.WebPage, "Pricing page");
        var changelog = _h.AddSource(ConnectorType.Rss, "Changelog feed");
        var section = new LiveSection(_h.Doc.Id, _h.Acme.Id, "Pricing", "Keep the prices.", LiveSectionMode.KeepCurrent, ChangesMode.AskFirst,
            SectionRhythm.OnChange(), AddPosition.Top, _h.Owner.Id, DateTime.UtcNow, DateTime.UtcNow);
        section.SetInputs([new SectionInputSpec(SectionInputKind.Source, pricing.Id), new SectionInputSpec(SectionInputKind.Source, changelog.Id)], DateTime.UtcNow);
        section.SetPendingSuggestions(1);
        _h.Store.Sections.Add(section);
        var token = await PublishAsync();
        async Task<(DateTime? CheckedAt, bool UnderReview)> Read()
        {
            var shown = (await _h.Anonymous().GetFromJsonAsync<JsonElement>($"/api/public/{token}")).GetProperty("sections").EnumerateArray().Single();
            var at = shown.GetProperty("checkedAt");
            return (at.ValueKind == JsonValueKind.Null ? null : at.GetDateTime(), shown.GetProperty("underReview").GetBoolean());
        }

        pricing.RecordCheck(new DateTime(2026, 12, 7, 9, 40, 0, DateTimeKind.Utc), error: null, changed: true, TimeSpan.FromDays(1));
        (await Read()).Should().Be((null, false), "the feed was never read, and nobody chose to say that a change waits");
        changelog.RecordCheck(new DateTime(2026, 12, 8, 11, 0, 0, DateTimeKind.Utc), error: null, changed: true, TimeSpan.FromDays(1));
        (await Read()).CheckedAt.Should().Be(new DateTime(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc), "the source read longest ago decides, to the hour");

        await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { showWaiting = true });
        (await Read()).UnderReview.Should().BeTrue();
        section.SetPendingSuggestions(0);
        (await Read()).UnderReview.Should().BeFalse();
    }

    [Fact]
    public async Task ThePageImageRoute_ServesOnlyImagesOfTheWorkspaceInTheCurrentRender()
    {
        var shown = _h.AddFile(_h.Acme, _h.Doc);
        var notShown = _h.AddFile(_h.Acme, _h.Doc);
        var pdf = _h.AddFile(_h.Acme, _h.Doc, "application/pdf", "terms.pdf");
        var foreign = _h.AddFile(_h.Other, _h.Foreign);
        _h.Collab.Renders[_h.Doc.Id] = new CollabRender(JsonDocument.Parse($$$"""
            {"type":"doc","content":[
              {"type":"image","attrs":{"fileId":"{{{shown.Id}}}","alt":"Chart"}},
              {"type":"image","attrs":{"fileId":"{{{pdf.Id}}}"}},
              {"type":"image","attrs":{"fileId":"{{{foreign.Id}}}"}},
              {"type":"image","attrs":{"fileId":"not-a-uuid"}}
            ]}
            """).RootElement, "render-images");
        var token = await PublishAsync();
        var reader = _h.Anonymous();

        var content = (await reader.GetFromJsonAsync<JsonElement>($"/api/public/{token}")).GetProperty("content").GetProperty("content");
        content.EnumerateArray().Select(n => n.GetProperty("attrs").GetProperty("fileId")).Select(f => f.ValueKind == JsonValueKind.Null ? null : f.GetString())
            .Should().Equal($"/api/public/{token}/files/{shown.Id}", $"/api/public/{token}/files/{pdf.Id}", $"/api/public/{token}/files/{foreign.Id}", null);

        var image = await reader.GetAsync($"/api/public/{token}/files/{shown.Id}");
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        image.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        (image.Headers.CacheControl!.Private, image.Headers.CacheControl.NoCache).Should().Be((true, true));
        image.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        image.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("sandbox");
        image.Content.Headers.ContentDisposition!.DispositionType.Should().Be("inline");

        foreach (var (file, because) in new[] { (notShown.Id, "not in the render"), (pdf.Id, "not an image"), (foreign.Id, "another workspace's"), (Guid.NewGuid(), "unknown") })
            (await reader.GetAsync($"/api/public/{token}/files/{file}")).StatusCode.Should().Be(HttpStatusCode.NotFound, because);
        (await reader.GetAsync($"/api/public/{SecretTokens.Create("")}/files/{shown.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public void TheRenderCache_FollowsTheStateHash_AndStaysWithinItsBounds()
    {
        var cache = new Arxtic.Application.Documents.PublicPages.PublicRenderCache();
        var small = new CollabRender(JsonDocument.Parse("""{"type":"doc"}""").RootElement, "r");
        var document = Guid.NewGuid();

        cache.Set(document, "s1", small);
        cache.Get(document, "s1").Should().BeSameAs(small);
        cache.Get(document, "s2").Should().BeNull("the stored state changed");
        cache.Get(document, null).Should().BeNull();
        cache.Drop(document);
        cache.Get(document, "s1").Should().BeNull();

        for (var i = 0; i < Arxtic.Application.Documents.PublicPages.PublicRenderCache.MaxEntries + 10; i++)
            cache.Set(Guid.NewGuid(), "s", small);
        cache.Count.Should().Be(Arxtic.Application.Documents.PublicPages.PublicRenderCache.MaxEntries);

        var big = new CollabRender(JsonDocument.Parse($$"""{"text":"{{new string('x', 12 * 1024 * 1024)}}"}""").RootElement, "big");
        for (var i = 0; i < 8; i++)
            cache.Set(Guid.NewGuid(), "s", big);
        cache.Count.Should().BeLessThan(Arxtic.Application.Documents.PublicPages.PublicRenderCache.MaxEntries, "64 MiB holds five of them");
        var huge = new CollabRender(JsonDocument.Parse($$"""{"text":"{{new string('x', 20 * 1024 * 1024)}}"}""").RootElement, "huge");
        var id = Guid.NewGuid();
        cache.Set(id, "s", huge);
        cache.Get(id, "s").Should().BeNull("one render over a quarter of the budget isn't kept");
    }

    // ---- signed URLs and the file routes (C22) ----

    [Fact]
    public async Task SignedUrls_OpenTheFileSignedOut_AndRefuseTamperingExpiryAndOtherPurposes()
    {
        var file = _h.AddFile(_h.Acme, _h.Doc);
        var other = _h.AddFile(_h.Acme, _h.Doc);
        var foreign = _h.AddFile(_h.Other, _h.Foreign);
        var signedUrls = await JsonAsync(await _h.As(_h.Viewer).PostAsJsonAsync(_h.Url("files/sign"), new { fileIds = new[] { file.Id, foreign.Id } }),
            HttpStatusCode.OK);
        var urls = signedUrls.GetProperty("urls");
        urls.EnumerateObject().Select(p => p.Name).Should().Equal(new[] { file.Id.ToString() }, "another workspace's file is left out");
        var url = urls.GetProperty(file.Id.ToString()).GetString()!;
        url.Should().StartWith($"/api/files/{file.Id}?exp=");

        var reader = _h.Anonymous();
        var ok = await reader.GetAsync(url);
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ok.Content.ReadAsByteArrayAsync()).Should().Equal(0x89, 0x50, 0x4e, 0x47);
        ok.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        ok.Headers.CacheControl!.MaxAge.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(15));
        var query = System.Web.HttpUtility.ParseQueryString(new Uri("http://x" + url).Query);
        var exp = query["exp"]!;
        var sig = query["sig"]!;
        long.Parse(exp).Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds(), 5);

        await using var scope = _h.Factory.Services.CreateAsyncScope();
        var secret = scope.ServiceProvider.GetRequiredService<AppSecret>();
        var signer = scope.ServiceProvider.GetRequiredService<SignedFileUrls>();
        var wrongPurpose = secret.Sign("archives", $"{file.Id:D}\n{exp}");
        foreach (var (bad, because) in new[]
                 {
                     ($"/api/files/{file.Id}?exp={exp}&sig={sig[..^2]}AA", "a tampered signature"),
                     ($"/api/files/{file.Id}?exp={long.Parse(exp) + 60}&sig={sig}", "a tampered expiry"),
                     ($"/api/files/{other.Id}?exp={exp}&sig={sig}", "another file"),
                     ($"/api/files/{file.Id}?exp={exp}&sig={wrongPurpose}", "a signature for another purpose"),
                     (signer.Path(file.Id, DateTimeOffset.UtcNow.AddSeconds(-1)), "an expired URL"),
                     (signer.Path(file.Id, DateTimeOffset.UtcNow.AddDays(8)), "more than 7 days ahead"),
                     ($"/api/files/{file.Id}?exp={exp}", "no signature"),
                     ($"/api/files/{file.Id}", "nothing"),
                     ($"/api/files/{file.Id}?exp=1e9&sig={sig}", "not a number")
                 })
            (await reader.GetAsync(bad)).StatusCode.Should().Be(HttpStatusCode.NotFound, because);

        (await _h.As(_h.Gus).PostAsJsonAsync(_h.Url("files/sign"), new { fileIds = new[] { file.Id } })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Owner).PostAsJsonAsync(_h.Url("files/sign"), new { fileIds = Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()) }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _h.As(_h.Owner).PostAsJsonAsync(_h.Url("files/sign"), new { fileIds = Array.Empty<Guid>() })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task VisitorsAndGuestsStopAtThePlansDownloads_WhileMembersGoOnToTwiceAsMuch()
    {
        const int size = 400 * 1024;
        TestWorkspaces.SetPlan(_h.Acme, TestWorkspaces.Limited(EntitlementKeys.Limits.MonthlyDeliveryMb, 1));
        _h.Share(_h.Doc, _h.Gwen, ShareAccess.View);
        var file = _h.AddFile(_h.Acme, _h.Doc, size: size);
        var render = new CollabRender(JsonSerializer.SerializeToElement(
            new { type = "doc", content = new[] { new { type = "image", attrs = new { fileId = file.Id } } } }), "note");
        _h.Collab.Renders[_h.Doc.Id] = render;
        var onThePage = $"/api/public/{await PublishAsync()}/files/{file.Id}";
        var shared = $"/api/shared/documents/{_h.Doc.Id}";
        async Task<string> SignedAsync(HttpClient client, string url) =>
            (await JsonAsync(await client.PostAsJsonAsync(url, new { fileIds = new[] { file.Id } }), HttpStatusCode.OK))
                .GetProperty("urls").GetProperty(file.Id.ToString()).GetString()!;
        var gwen = _h.As(_h.Gwen);
        var viewer = _h.As(_h.Viewer);
        var guests = await SignedAsync(gwen, shared + "/files/sign");
        var members = await SignedAsync(viewer, _h.Url("files/sign"));
        guests.Should().NotContain("member");

        foreach (var url in new[] { onThePage, guests })
            (await _h.Anonymous().GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var (client, url) in new[] { (_h.Anonymous(), onThePage), (_h.Anonymous(), guests), (gwen, $"{shared}/files/{file.Id}") })
        {
            var refused = await client.GetAsync(url);
            (refused.StatusCode, await ProblemTypeAsync(refused)).Should().Be((HttpStatusCode.TooManyRequests, "download-limit"));
        }
        foreach (var url in new[] { guests + "&member=true", members.Replace("&member=true", ""), members + "x" })
            (await _h.Anonymous().GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, "who may pass the limit is signed");

        foreach (var url in new[] { members, _h.Url($"files/{file.Id}"), members })
            (await viewer.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await viewer.GetAsync(members)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "twice the limit is reached");

        var usage = await viewer.GetFromJsonAsync<JsonElement>(_h.Url("files/usage"));
        usage.GetProperty("storedBytes").GetInt64().Should().Be(size);
        usage.GetProperty("downloadedBytes").GetInt64().Should().BeGreaterThanOrEqualTo(5 * size);
        usage.GetProperty("downloadsResetAt").GetDateTimeOffset().Should().BeAfter(DateTimeOffset.UtcNow).And.Subject!.Value.Day.Should().Be(1);
        (await gwen.GetAsync(_h.Url("files/usage"))).StatusCode.Should().Be(HttpStatusCode.NotFound, "not a member");
        (await viewer.GetAsync(_h.Url($"documents/{_h.Doc.Id}/export?format=html"))).StatusCode.Should().Be(HttpStatusCode.OK, "exports don't count");
    }

    [Fact]
    public async Task GuestsOpenTheDocumentsOwnFiles_AndNoOthers()
    {
        _h.Share(_h.Doc, _h.Gwen, ShareAccess.View);
        var uploaded = _h.AddFile(_h.Acme, _h.Doc);
        var shownOnly = _h.AddFile(_h.Acme, null);
        var elsewhere = _h.AddFile(_h.Acme, _h.AddDocument(_h.Acme, _h.Roadmap, _h.Owner, "Another"));
        _h.Documents.Projections[_h.Doc.Id] = (Projection.Parse($$"""{"v":1,"stateHash":"h","files":["{{shownOnly.Id}}","{{elsewhere.Id}}"],"wordCount":0}"""), DateTime.UtcNow);
        var gwen = _h.As(_h.Gwen);

        (await gwen.GetAsync($"/api/shared/documents/{_h.Doc.Id}/files/{uploaded.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await gwen.GetAsync($"/api/shared/documents/{_h.Doc.Id}/files/{shownOnly.Id}")).StatusCode.Should().Be(HttpStatusCode.OK, "the content shows it");
        (await gwen.GetAsync($"/api/shared/documents/{_h.Doc.Id}/files/{elsewhere.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await gwen.GetAsync($"/api/workspaces/{_h.Acme.Slug}/files/{uploaded.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "not a member");

        var signed = await JsonAsync(await gwen.PostAsJsonAsync($"/api/shared/documents/{_h.Doc.Id}/files/sign",
            new { fileIds = new[] { uploaded.Id, shownOnly.Id, elsewhere.Id } }), HttpStatusCode.OK);
        signed.GetProperty("urls").EnumerateObject().Select(p => Guid.Parse(p.Name)).Should().BeEquivalentTo([uploaded.Id, shownOnly.Id]);
        (await _h.As(_h.Tess).PostAsJsonAsync($"/api/shared/documents/{_h.Doc.Id}/files/sign", new { fileIds = new[] { uploaded.Id } }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "no access");
    }

    [Fact]
    public async Task AReferenceCannotGrantAccessToAnotherDocumentsAttachment()
    {
        var restricted = _h.AddDocument(_h.Acme, _h.Roadmap, _h.Owner, "Private");
        restricted.SetRestricted(true);
        var file = _h.AddFile(_h.Acme, restricted);
        var mine = _h.AddFile(_h.Acme, _h.Doc);
        _h.Documents.Projections[_h.Doc.Id] = (FakeCollabClient.ProjectionOf("Note") with { Files = [file.Id, mine.Id] }, DateTime.UtcNow);
        _h.Collab.ExportImages.AddRange([file.Id, mine.Id]);
        var image = new { type = "image", attrs = new { fileId = file.Id } };
        var render = new CollabRender(JsonSerializer.SerializeToElement(new { type = "doc", content = new[] { image } }), "note");
        _h.Collab.Renders[_h.Doc.Id] = render;
        _h.Collab.ReaderRenders[_h.Doc.Id] = render;
        var page = await PublishAsync();
        (await _h.Anonymous().GetAsync($"/api/public/{page}/files/{file.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        _h.Share(_h.Doc, _h.Gwen, ShareAccess.View);
        var member = _h.As(_h.Member);
        var url = _h.Url($"documents/{_h.Doc.Id}");
        var grant = _h.Share(restricted, _h.Member, ShareAccess.View);
        var before = await member.GetStringAsync(url + "/export?format=html");
        before.Should().Contain($"/api/files/{file.Id}?exp=");
        _h.Sharing.Shares.Remove(grant);

        foreach (var (client, path) in new[] { (member, url), (_h.As(_h.Gwen), $"/api/shared/documents/{_h.Doc.Id}") })
        {
            var html = await client.GetStringAsync(path + "/export?format=html");
            html.Should().Contain($"/api/files/{mine.Id}?exp=").And.NotContain($"/api/files/{file.Id}?exp=");
            (await client.GetAsync(path + "/export?format=docx")).EnsureSuccessStatusCode();
            _h.Collab.DocxExports[^1].Images.Keys.Should().Equal(mine.Id);
        }
        (await member.PostAsync(url + "/duplicate", null)).EnsureSuccessStatusCode();
        _h.Files.Files.Should().HaveCount(2, "the copy must not acquire the restricted attachment");
    }

    [Fact]
    public async Task HtmlExports_SignTheirImages_ForAWeek_AndNoOthers()
    {
        var mine = _h.AddFile(_h.Acme, _h.Doc);
        var foreign = _h.AddFile(_h.Other, _h.Foreign);
        _h.Collab.ExportImages.AddRange([mine.Id, foreign.Id]);

        var html = await (await _h.As(_h.Viewer).GetAsync(_h.Url($"documents/{_h.Doc.Id}/export?format=html"))).Content.ReadAsStringAsync();

        _h.Collab.ExportFileUrls.Single().Should().MatchRegex("^https://arxtic-export\\.invalid/[0-9a-f]{32}/\\{id\\}$");
        html.Should().NotContain("arxtic-export.invalid");
        var src = System.Text.RegularExpressions.Regex.Matches(html, "src=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToList();
        src.Should().HaveCount(2);
        src[0].Should().StartWith($"https://arxtic.example.com/api/files/{mine.Id}?exp=");
        src[1].Should().BeEmpty("another workspace's file gets no URL");
        var exp = long.Parse(System.Web.HttpUtility.ParseQueryString(new Uri(src[0].Replace("&amp;", "&")).Query)["exp"]!);
        exp.Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds(), 5);
        (await _h.Anonymous().GetAsync(new Uri(src[0]).PathAndQuery)).StatusCode.Should().Be(HttpStatusCode.OK, "it loads from a saved file");

        _h.Share(_h.Doc, _h.Gwen, ShareAccess.View);
        var guestHtml = await (await _h.As(_h.Gwen).GetAsync($"/api/shared/documents/{_h.Doc.Id}/export?format=html")).Content.ReadAsStringAsync();
        guestHtml.Should().Contain($"/api/files/{mine.Id}?exp=").And.NotContain(foreign.Id + "?exp=");
    }

    [Fact]
    public async Task ARenderAheadOfPersistence_IsNeverCachedUnderTheOldHash()
    {
        var token = await PublishAsync();
        var reader = _h.Anonymous();
        _h.Collab.Renders[_h.Doc.Id] = new CollabRender(JsonDocument.Parse("""{"type":"doc","content":[]}""").RootElement, "transient", "ahead");
        (await reader.GetAsync($"/api/public/{token}")).Headers.ETag!.Tag.Should().Contain("transient");
        _h.Collab.Renders.Remove(_h.Doc.Id);
        (await reader.GetAsync($"/api/public/{token}")).Headers.ETag!.Tag.Should().Contain("render-1");
    }

    [Fact]
    public async Task AVerification_ShowsAsLastVerified_WithNoName_AndRefreshesTheETag()
    {
        var token = await PublishAsync();
        var reader = _h.Anonymous();
        var before = await reader.GetAsync($"/api/public/{token}");
        (await before.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("lastVerifiedAt").ValueKind.Should().Be(JsonValueKind.Null);
        var etag = before.Headers.ETag!.Tag;
        etag.Should().StartWith("\"render-1.1.").And.NotContain(".v", "a page never verified has no verified part");

        (await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/review/verify"), new { note = "Prices checked" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/public/{token}");
        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        var after = await reader.SendAsync(request);
        after.StatusCode.Should().Be(HttpStatusCode.OK, "the verification changes the page");
        after.Headers.ETag!.Tag.Should().StartWith(etag.TrimEnd('"') + ".v");
        var body = await after.Content.ReadAsStringAsync();
        var page = JsonDocument.Parse(body).RootElement;
        page.GetProperty("lastVerifiedAt").GetDateTime().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        body.Should().NotContain("Max").And.NotContain("Prices checked", "who verified and their note stay inside the workspace");
    }

    [Fact]
    public async Task ARename_AndWhatTheSectionsAndCitationsSay_RefreshTheETag()
    {
        var token = await PublishAsync();
        var reader = _h.Anonymous();
        var etag = (await reader.GetAsync($"/api/public/{token}")).Headers.ETag!.Tag;

        _h.Doc.Rename("Competitor brief, March");

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/public/{token}");
        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        var renamed = await reader.SendAsync(request);
        renamed.StatusCode.Should().Be(HttpStatusCode.OK, "an open page takes the new title");
        (await renamed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().Should().Be("Competitor brief, March");

        var link = NewLink.PublicPage(_h.Doc, showCitations: true, showWaiting: false, null, _h.Owner.Id, DateTime.UtcNow);
        var render = new CollabRender(JsonDocument.Parse("{}").RootElement, "render-1");
        DateTime changed = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        PublicSectionView section = new(Guid.NewGuid(), "Prices", changed, CheckedAt: changed, UnderReview: false);
        PublicCitationView citation = new("Pricing page", "https://example.com/pricing", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        string Tag(PublicSectionView s, PublicCitationView? c) => PublicPageReader.ETag(render, link, "Title", [s], c is null ? null : [c]);
        new[]
        {
            Tag(section, null), Tag(section, citation), Tag(section with { Title = "Plans" }, citation),
            Tag(section with { LastChangedAt = section.LastChangedAt!.Value.AddDays(1) }, citation),
            Tag(section with { CheckedAt = changed.AddHours(1) }, citation), Tag(section with { UnderReview = true }, citation),
            Tag(section, citation with { Name = "Plans page" }), Tag(section, citation with { FetchedAt = citation.FetchedAt!.Value.AddHours(1) })
        }.Should().OnlyHaveUniqueItems();
        Tag(section, citation).Should().Be(Tag(section, citation));
    }

    private async Task<string> PublishAsync() =>
        (await JsonAsync(await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/public-page"), new { }), HttpStatusCode.OK))
            .GetProperty("url").GetString()!.Split('/').Last();
}
