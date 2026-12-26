using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Arxtic.Tests.Sharing.SharingHarness;

namespace Arxtic.Tests.Sharing;

/// <summary>
/// Sharing through the API (CONTRACTS C16, C17): levels and collab tokens, the share dialog, candidates, shares, the
/// Signed link's whole life (create, redeem, lower, rotate, revoke, expire) with the C16.7 disconnects checked on the
/// fake to the millisecond, the guests limit, leaving, and "Shared with me".
/// </summary>
public sealed class SharingApiTests : IAsyncLifetime
{
    private SharingHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new SharingHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    // ---- levels and collab tokens (C16.1, C17) ----

    [Fact]
    public async Task AShare_RaisesAViewerToComment_AndTheTokensFollowTheLevel()
    {
        _h.Share(_h.Doc, _h.Viewer2, ShareAccess.Comment);

        (await _h.As(_h.Viewer).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}"))).GetProperty("access").GetString().Should().Be("View");
        (await _h.As(_h.Viewer2).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}"))).GetProperty("access").GetString().Should().Be("Comment");

        var viewer = await TokenAsync(_h.As(_h.Viewer), _h.Url($"documents/{_h.Doc.Id}/collab-token"));
        viewer.Name.Should().Be($"view:{_h.Doc.Id}", "View connects to the reader document (C18)");
        viewer.Claims["acc"].GetString().Should().Be("view");
        viewer.Claims.Should().NotContainKey("gst");

        var commenter = await TokenAsync(_h.As(_h.Viewer2), _h.Url($"documents/{_h.Doc.Id}/collab-token"));
        commenter.Name.Should().Be($"doc:{_h.Doc.Id}");
        commenter.Claims["acc"].GetString().Should().Be("comment");

        var editor = await TokenAsync(_h.As(_h.Member), _h.Url($"documents/{_h.Doc.Id}/collab-token"));
        (editor.Name, editor.Claims["acc"].GetString()).Should().Be(($"doc:{_h.Doc.Id}", "edit"));
    }

    [Fact]
    public async Task Guests_GetTokensFromTheSharedRoute_WithGst_AndAreCappedAtComment()
    {
        _h.Share(_h.Doc, _h.Gwen, ShareAccess.Comment);
        _h.Redeemed(_h.Link(_h.Doc, ShareAccess.View), _h.Gus);

        var gwen = await TokenAsync(_h.As(_h.Gwen), $"/api/shared/documents/{_h.Doc.Id}/collab-token");
        gwen.Name.Should().Be($"doc:{_h.Doc.Id}");
        gwen.Claims["acc"].GetString().Should().Be("comment");
        gwen.Claims["gst"].GetBoolean().Should().BeTrue();
        gwen.Claims["ws"].GetString().Should().Be(_h.Acme.Id.ToString(), "ws stays the document's workspace");
        gwen.Claims["sub"].GetString().Should().Be(_h.Gwen.Id.ToString());

        var gus = await TokenAsync(_h.As(_h.Gus), $"/api/shared/documents/{_h.Doc.Id}/collab-token");
        (gus.Name, gus.Claims["acc"].GetString(), gus.Claims["gst"].GetBoolean()).Should().Be(($"view:{_h.Doc.Id}", "view", true));

        // A member through the shared route: their own level, no gst.
        var member = await TokenAsync(_h.As(_h.Member), $"/api/shared/documents/{_h.Doc.Id}/collab-token");
        member.Claims["acc"].GetString().Should().Be("edit");
        member.Claims.Should().NotContainKey("gst");

        var detail = await _h.As(_h.Gwen).GetFromJsonAsync<JsonElement>($"/api/shared/documents/{_h.Doc.Id}");
        detail.GetProperty("access").GetString().Should().Be("Comment");
        detail.GetProperty("isGuest").GetBoolean().Should().BeTrue();
        detail.GetProperty("workspaceName").GetString().Should().Be("Acme");
        detail.GetProperty("createdBy").GetProperty("name").GetString().Should().Be("Olivia");
        detail.GetRawText().Should().NotContain("@example.com", "no new route returns an email");
    }

    [Fact]
    public async Task TheTrash_LowersEveryoneToView_AndShutsGuestsOut()
    {
        _h.Share(_h.Doc, _h.Gwen, ShareAccess.Comment);
        _h.Doc.MoveToTrash(DateTime.UtcNow);

        (await TokenAsync(_h.As(_h.Member), _h.Url($"documents/{_h.Doc.Id}/collab-token"))).Claims["acc"].GetString().Should().Be("view");
        (await _h.As(_h.Gwen).PostAsync($"/api/shared/documents/{_h.Doc.Id}/collab-token", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Gwen).GetFromJsonAsync<JsonElement>("/api/shared")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task AMemberRemovedWithAShare_BecomesAGuestAtOnce()
    {
        _h.Share(_h.Doc, _h.Member, ShareAccess.Comment);
        _h.Factory.Workspaces.Members.RemoveAll(m => m.WorkspaceId == _h.Acme.Id && m.UserId == _h.Member.Id);
        var max = _h.As(_h.Member);

        (await max.GetAsync(_h.Url($"documents/{_h.Doc.Id}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var detail = await max.GetFromJsonAsync<JsonElement>($"/api/shared/documents/{_h.Doc.Id}");
        (detail.GetProperty("access").GetString(), detail.GetProperty("isGuest").GetBoolean()).Should().Be(("Comment", true));
        (await max.GetFromJsonAsync<JsonElement>("/api/shared"))[0].GetProperty("id").GetGuid().Should().Be(_h.Doc.Id);
    }

    [Fact]
    public async Task Suggestions_ArePendingOnlyFromComment_AndGuestsGetSafeCitations()
    {
        var web = _h.AddSource(ConnectorType.WebPage, "Pricing page");
        var api = _h.AddSource(ConnectorType.Api, "Billing API");
        var (pending, resolved) = _h.AddSuggestions(_h.Doc, web, api);
        _h.Share(_h.Doc, _h.Viewer2, ShareAccess.Comment);
        _h.Share(_h.Doc, _h.Gwen, ShareAccess.Comment);
        _h.Redeemed(_h.Link(_h.Doc, ShareAccess.Comment), _h.Gus);
        _h.Sharing.Links.Single().Change(ShareAccess.View, null, DateTime.UtcNow);

        async Task<List<Guid>> Ids(HttpClient client, string url) =>
            (await client.GetFromJsonAsync<JsonElement>(url)).EnumerateArray().Select(s => s.GetProperty("id").GetGuid()).ToList();

        (await Ids(_h.As(_h.Viewer), _h.Url($"documents/{_h.Doc.Id}/suggestions"))).Should().Equal(resolved.Id);
        (await Ids(_h.As(_h.Viewer2), _h.Url($"documents/{_h.Doc.Id}/suggestions"))).Should().BeEquivalentTo([pending.Id, resolved.Id]);
        (await Ids(_h.As(_h.Gus), $"/api/shared/documents/{_h.Doc.Id}/suggestions")).Should().Equal([resolved.Id], "the link was lowered to View");
        (await Ids(_h.As(_h.Gwen), $"/api/shared/documents/{_h.Doc.Id}/suggestions?status=Pending")).Should().Equal(pending.Id);

        var citations = (await _h.As(_h.Gwen).GetFromJsonAsync<JsonElement>($"/api/shared/documents/{_h.Doc.Id}/suggestions?status=Pending"))[0]
            .GetProperty("edits")[0].GetProperty("citations").EnumerateArray().ToList();
        citations.Select(c => c.GetProperty("name").GetString()).Should().Equal("Pricing page", "Billing API");
        citations[0].GetProperty("url").GetString().Should().Be("https://internal.example/Pricing%20page", "web pages are public by nature");
        citations[1].GetProperty("url").ValueKind.Should().Be(JsonValueKind.Null, "an API source's URL may carry a token");
        citations.Should().AllSatisfy(c =>
        {
            c.GetProperty("sourceId").ValueKind.Should().Be(JsonValueKind.Null);
            c.GetProperty("quote").GetString().Should().Be("Starter is $15");
        });

        var memberCitations = (await _h.As(_h.Member).GetFromJsonAsync<JsonElement>($"/api/shared/documents/{_h.Doc.Id}/suggestions?status=Pending"))[0]
            .GetProperty("edits")[0].GetProperty("citations");
        memberCitations[1].GetProperty("url").GetString().Should().NotBeNull("members see what they'd see in the workspace");
    }

    [Fact]
    public async Task SharedSections_AreBadgesOnly()
    {
        var section = new Arxtic.Domain.LiveSections.LiveSection(_h.Doc.Id, _h.Acme.Id, "Pricing", "Keep the prices current from the pricing page",
            Arxtic.Domain.LiveSections.LiveSectionMode.KeepCurrent, Arxtic.Domain.LiveSections.ChangesMode.AskFirst,
            Arxtic.Domain.LiveSections.SectionRhythm.OnChange("UTC"), Arxtic.Domain.LiveSections.AddPosition.Top, _h.Owner.Id, DateTime.UtcNow, DateTime.UtcNow);
        var source = _h.AddSource(ConnectorType.WebPage, "Pricing page");
        var read = new DateTime(2026, 12, 7, 9, 40, 0, DateTimeKind.Utc);
        source.RecordCheck(read, error: null, changed: true, TimeSpan.FromDays(1));
        var note = _h.AddSource(ConnectorType.Manual, "Notes");
        section.SetInputs([new(Arxtic.Domain.LiveSections.SectionInputKind.Source, source.Id), new(Arxtic.Domain.LiveSections.SectionInputKind.Source, note.Id)], DateTime.UtcNow);
        _h.Store.Sections.Add(section);
        _h.Share(_h.Doc, _h.Gwen, ShareAccess.View);

        var badges = await _h.As(_h.Gwen).GetFromJsonAsync<JsonElement>($"/api/shared/documents/{_h.Doc.Id}/sections");

        badges.GetArrayLength().Should().Be(1);
        badges[0].EnumerateObject().Select(p => p.Name).Should().Equal("id", "title", "mode", "state", "lastChangedAt", "sources", "checkedAt");
        badges[0].GetProperty("sources").GetInt32().Should().Be(2);
        badges[0].GetProperty("checkedAt").GetDateTime().Should().Be(read, "a note has nothing to check");
        badges.GetRawText().Should().NotContain("Keep the prices current", "readers never see instructions").And.NotContain("Pricing page", "nor which sources");
    }

    [Theory]
    [InlineData("md", "text/markdown")]
    [InlineData("markdown", "text/markdown")]
    [InlineData("MARKDOWN", "text/markdown")]
    [InlineData("", "text/markdown")]
    [InlineData("html", "text/html")]
    [InlineData("docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    public async Task Export_TakesEveryFormat_OnTheWorkspaceAndSharedRoutes(string format, string mediaType)
    {
        _h.Share(_h.Doc, _h.Gwen, ShareAccess.View);

        foreach (var (who, url) in new[]
                 {
                     (_h.Member, _h.Url($"documents/{_h.Doc.Id}/export?format={format}")),
                     (_h.Viewer, _h.Url($"documents/{_h.Doc.Id}/export?format={format}")),
                     (_h.Gwen, $"/api/shared/documents/{_h.Doc.Id}/export?format={format}")
                 })
        {
            var response = await _h.As(who).GetAsync(url);
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"{who.Name}: {url}: {await response.Content.ReadAsStringAsync()}");
            response.Content.Headers.ContentType!.MediaType.Should().Be(mediaType, url);
            response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        }
        foreach (var url in new[] { _h.Url($"documents/{_h.Doc.Id}/export?format=pdf"), $"/api/shared/documents/{_h.Doc.Id}/export?format=pdf" })
            (await _h.As(_h.Owner).GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.BadRequest, url);
    }

    [Fact]
    public async Task SharedExport_IsTheDocument_WithItsImagesMarkedForSigning()
    {
        _h.Share(_h.Doc, _h.Gwen, ShareAccess.View);

        var response = await _h.As(_h.Gwen).GetAsync($"/api/shared/documents/{_h.Doc.Id}/export?format=html");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        _h.Collab.ExportFileUrls.Single().Should().MatchRegex("^https://arxtic-export\\.invalid/[0-9a-f]{32}/\\{id\\}$");
    }

    // ---- the share dialog and candidates (C16.4) ----

    [Fact]
    public async Task Sharing_ShowsWhoHasAccess_WithLinkUrlsOnlyForThoseWhoManage()
    {
        var link = _h.Link(_h.Doc, ShareAccess.Comment);
        _h.Redeemed(link, _h.Gus);
        _h.Share(_h.Doc, _h.Viewer2, ShareAccess.Comment);

        var owner = await _h.As(_h.Owner).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}/sharing"));
        owner.GetProperty("access").GetString().Should().Be("Edit");
        owner.GetProperty("canManage").GetBoolean().Should().BeTrue();
        owner.GetProperty("canPublish").GetBoolean().Should().BeTrue();
        owner.GetProperty("link").GetProperty("url").GetString().Should().Be($"https://arxtic.example.com/l/{InMemoryDocumentSharingRepository.Token(link)}");
        owner.GetProperty("link").GetProperty("access").GetString().Should().Be("Comment");
        owner.GetProperty("link").GetProperty("redemptions").GetInt32().Should().Be(1);
        owner.GetProperty("link").GetProperty("createdBy").GetProperty("name").GetString().Should().Be("Olivia");
        owner.GetProperty("publicPage").ValueKind.Should().Be(JsonValueKind.Null);
        var shares = owner.GetProperty("shares").EnumerateArray().ToList();
        shares.Select(s => (s.GetProperty("user").GetProperty("name").GetString(), s.GetProperty("source").GetString(), s.GetProperty("isMember").GetBoolean()))
            .Should().BeEquivalentTo([("Gus", "Link", false), ("Vic", "Direct", true)]);
        owner.GetProperty("guests").GetProperty("count").GetInt32().Should().Be(1, "Gus; Vic is a member");
        owner.GetProperty("guests").GetProperty("limit").ValueKind.Should().Be(JsonValueKind.Null);
        owner.GetRawText().Should().NotContain("@example.com");

        var member = await _h.As(_h.Member).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}/sharing"));
        (member.GetProperty("canManage").GetBoolean(), member.GetProperty("canPublish").GetBoolean()).Should().Be((true, false), "publishing is Owners' and Admins'");

        var viewer = await _h.As(_h.Viewer).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}/sharing"));
        viewer.GetProperty("canManage").GetBoolean().Should().BeFalse();
        viewer.GetProperty("link").GetProperty("url").ValueKind.Should().Be(JsonValueKind.Null);
        viewer.GetProperty("shares").GetArrayLength().Should().Be(2, "Viewers see who has access");
    }

    [Fact]
    public async Task Candidates_AreViewersByPrefix_PlusOneExactMatch_AndAVerifiedEmailOnly()
    {
        _h.Share(_h.Doc, _h.Viewer, ShareAccess.Suggest); // the most a share gives a Viewer
        var owner = _h.As(_h.Owner);
        async Task<List<string>> Names(string q) =>
            (await FindAsync(owner, _h.Url($"documents/{_h.Doc.Id}/share-candidates"), q))
                .EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToList();

        (await Names("vic")).Should().Equal("Vic");
        (await Names("ver")).Should().BeEmpty("a share can't give Vera more");
        (await Names("max")).Should().BeEmpty("Members can already edit");
        (await Names("gus")).Should().BeEmpty("non-members only match exactly");

        // An email the provider didn't verify never matches; a verified one does.
        (await Names("TESS@example.com")).Should().BeEmpty();
        (await _h.As(_h.Tess, emailVerified: true).GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        _h.Tess.EmailVerified.Should().BeTrue();
        (await Names("TESS@example.com")).Should().Equal("Tess");
        // The same address with no email_verified claim isn't trusted.
        (await _h.As(_h.Tess).GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        (await Names("tess@example.com")).Should().BeEmpty();

        (await _h.As(_h.Gus, emailVerified: true).GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        var candidates = await FindAsync(owner, _h.Url($"documents/{_h.Doc.Id}/share-candidates"), _h.Gus.Email!);
        var gus = candidates[0];
        gus.GetProperty("userId").GetGuid().Should().Be(_h.Gus.Id);
        gus.GetProperty("isMember").GetBoolean().Should().BeFalse();
        gus.GetProperty("role").ValueKind.Should().Be(JsonValueKind.Null);
        gus.GetProperty("currentAccess").ValueKind.Should().Be(JsonValueKind.Null);
        candidates.GetRawText().Should().NotContain("@example.com");

        (await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/share-candidates"), new { q = "ab" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Candidates_SkipAnAmbiguousVerifiedEmail()
    {
        (await _h.As(_h.Tess, emailVerified: true).GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        var twin = new Arxtic.Domain.Users.User("user|tess-2", "Tess Two", "tess@example.com", emailVerified: true);
        _h.Factory.Users.Users.Add(twin);

        (await FindAsync(_h.As(_h.Owner), _h.Url($"documents/{_h.Doc.Id}/share-candidates"), "tess@example.com"))
            .GetArrayLength().Should().Be(0, "two people with one address can't say who");
    }

    [Fact]
    public async Task Candidates_AreLimitedPerUser()
    {
        var owner = _h.As(_h.Owner);
        for (var i = 0; i < 30; i++)
            (await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/share-candidates"), new { q = "vic" })).StatusCode.Should().Be(HttpStatusCode.OK);

        var limited = await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/share-candidates"), new { q = "vic" });

        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await ProblemTypeAsync(limited)).Should().Be("rate-limited");
    }

    // ---- shares (C16.3, C16.5, C16.7) ----

    [Fact]
    public async Task Shares_AreCreatedChangedAndRemoved_AndLoweringDisconnectsToTheMillisecond()
    {
        var owner = _h.As(_h.Owner);

        var created = await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/shares"), new { userId = _h.Tess.Id, access = "Comment" }),
            HttpStatusCode.Created);
        var shareId = created.GetProperty("id").GetGuid();
        created.GetProperty("access").GetString().Should().Be("Comment");
        created.GetProperty("source").GetString().Should().Be("Direct");
        created.GetProperty("createdBy").GetProperty("name").GetString().Should().Be("Olivia");
        _h.Collab.Disconnects.Should().BeEmpty("a raised level needs no call");
        (await _h.As(_h.Tess).GetFromJsonAsync<JsonElement>($"/api/shared/documents/{_h.Doc.Id}")).GetProperty("access").GetString().Should().Be("Comment");

        var lowered = _h.Clock.Freeze();
        (await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"document-shares/{shareId}"), new { access = "View" }), HttpStatusCode.OK))
            .GetProperty("access").GetString().Should().Be("View");
        _h.Collab.Disconnects.Should().Equal((_h.Doc.Id, _h.Tess.Id, lowered));
        lowered.ToUnixTimeMilliseconds().Should().NotBe(lowered.ToUnixTimeSeconds() * 1000, "the cutoff keeps its milliseconds");

        _h.Clock.Now = lowered.AddMilliseconds(12);
        (await owner.DeleteAsync(_h.Url($"document-shares/{shareId}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _h.Collab.Disconnects.Last().Should().Be((_h.Doc.Id, _h.Tess.Id, lowered.AddMilliseconds(12)));
        (await _h.As(_h.Tess).GetAsync($"/api/shared/documents/{_h.Doc.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _h.Sharing.Shares.Should().BeEmpty();
    }

    [Fact]
    public async Task SharingAgain_ChangesTheDirectShare_AndLoweringItDisconnects()
    {
        var owner = _h.As(_h.Owner);
        await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/shares"), new { userId = _h.Tess.Id, access = "Comment" }), HttpStatusCode.Created);
        var at = _h.Clock.Freeze();

        await JsonAsync(await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/shares"), new { userId = _h.Tess.Id, access = "View" }), HttpStatusCode.Created);

        _h.Sharing.Shares.Should().ContainSingle().Which.Access.Should().Be(ShareAccess.View);
        _h.Collab.Disconnects.Should().Equal((_h.Doc.Id, _h.Tess.Id, at));
    }

    [Fact]
    public async Task Shares_RefuseEditNeedlessLevelsTheTrashAndUnknownPeople()
    {
        var owner = _h.As(_h.Owner);
        async Task<(HttpStatusCode, string?)> Share(Guid userId, string access)
        {
            var response = await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/shares"), new { userId, access });
            var body = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, body.Contains("\"type\"") ? JsonDocument.Parse(body).RootElement.GetProperty("type").GetString() : null);
        }

        (await Share(_h.Tess.Id, "Edit")).Should().Be((HttpStatusCode.UnprocessableEntity, "share-level-not-allowed"));
        (await Share(_h.Member.Id, "Comment")).Should().Be((HttpStatusCode.UnprocessableEntity, "share-not-needed"));
        (await Share(_h.Viewer.Id, "View")).Should().Be((HttpStatusCode.UnprocessableEntity, "share-not-needed"));
        (await Share(_h.Viewer.Id, "Comment")).Item1.Should().Be(HttpStatusCode.Created, "a share raises a Viewer to Comment");
        (await Share(Guid.NewGuid(), "View")).Item1.Should().Be(HttpStatusCode.NotFound);
        (await owner.PostAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/shares"), new { userId = _h.Tess.Id, access = "Admin" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        _h.Doc.MoveToTrash(DateTime.UtcNow);
        (await Share(_h.Tess.Id, "View")).Should().Be((HttpStatusCode.Conflict, "document-in-trash"));
        var link = await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "View" });
        (link.StatusCode, await ProblemTypeAsync(link)).Should().Be((HttpStatusCode.Conflict, "document-in-trash"));
    }

    [Fact]
    public async Task TheGuestsLimit_RefusesANewGuest_ButNeverMembersOrExistingGuests()
    {
        await using var h = new SharingHarness();
        TestWorkspaces.SetPlan(h.Acme, TestWorkspaces.Limited("guests", 1));
        var owner = h.As(h.Owner);
        var second = h.AddDocument(h.Acme, h.Roadmap, h.Owner, "Second");

        (await owner.PostAsJsonAsync(h.Url($"documents/{h.Doc.Id}/shares"), new { userId = h.Tess.Id, access = "View" })).StatusCode.Should().Be(HttpStatusCode.Created);
        var refused = await owner.PostAsJsonAsync(h.Url($"documents/{h.Doc.Id}/shares"), new { userId = h.Uma.Id, access = "View" });
        refused.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        (problem.GetProperty("type").GetString(), problem.GetProperty("limit").GetString(), problem.GetProperty("max").GetInt32())
            .Should().Be(("limit-reached", "guests", 1));

        (await owner.PostAsJsonAsync(h.Url($"documents/{second.Id}/shares"), new { userId = h.Tess.Id, access = "Comment" }))
            .StatusCode.Should().Be(HttpStatusCode.Created, "Tess is already a guest");
        (await owner.PostAsJsonAsync(h.Url($"documents/{h.Doc.Id}/shares"), new { userId = h.Viewer.Id, access = "Comment" }))
            .StatusCode.Should().Be(HttpStatusCode.Created, "members never count");

        var link = await JsonAsync(await owner.PutAsJsonAsync(h.Url($"documents/{h.Doc.Id}/link"), new { access = "View" }), HttpStatusCode.OK);
        var token = link.GetProperty("url").GetString()!.Split('/').Last();
        var redeem = await h.As(h.Uma).PostAsync($"/api/links/{token}/redeem", null);
        (redeem.StatusCode, await ProblemTypeAsync(redeem)).Should().Be((HttpStatusCode.PaymentRequired, "limit-reached"));
        (await h.As(h.Tess).PostAsync($"/api/links/{token}/redeem", null)).StatusCode.Should().Be(HttpStatusCode.OK, "an existing guest");

        var sharing = await owner.GetFromJsonAsync<JsonElement>(h.Url($"documents/{h.Doc.Id}/sharing"));
        (sharing.GetProperty("guests").GetProperty("count").GetInt32(), sharing.GetProperty("guests").GetProperty("limit").GetInt32()).Should().Be((1, 1));
    }

    // ---- the Signed link (C16.3, C16.7) ----

    [Fact]
    public async Task TheLink_IsRedeemedByGuestsAndMembers_AndAnswersWhereToGo()
    {
        var owner = _h.As(_h.Owner);
        var link = await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "Comment" }), HttpStatusCode.OK);
        var url = link.GetProperty("url").GetString()!;
        url.Should().StartWith("https://arxtic.example.com/l/");
        var token = url.Split('/').Last();
        token.Should().HaveLength(43);
        link.GetProperty("expiresAt").ValueKind.Should().Be(JsonValueKind.Null);
        link.GetProperty("redemptions").GetInt32().Should().Be(0);

        var gus = await JsonAsync(await _h.As(_h.Gus).PostAsync($"/api/links/{token}/redeem", null), HttpStatusCode.OK);
        gus.GetProperty("documentId").GetGuid().Should().Be(_h.Doc.Id);
        gus.GetProperty("access").GetString().Should().Be("Comment");
        gus.GetProperty("url").GetString().Should().Be($"/shared/d/{_h.Doc.Id}");
        gus.GetProperty("workspaceSlug").ValueKind.Should().Be(JsonValueKind.Null, "guests never learn the workspace's slug");

        var vera = await JsonAsync(await _h.As(_h.Viewer).PostAsync($"/api/links/{token}/redeem", null), HttpStatusCode.OK);
        (vera.GetProperty("access").GetString(), vera.GetProperty("url").GetString(), vera.GetProperty("workspaceSlug").GetString())
            .Should().Be(("Comment", $"/w/{_h.Acme.Slug}/d/{_h.Doc.Id}", _h.Acme.Slug));

        var max = await JsonAsync(await _h.As(_h.Member).PostAsync($"/api/links/{token}/redeem", null), HttpStatusCode.OK);
        max.GetProperty("access").GetString().Should().Be("Edit");
        _h.Sharing.Shares.Select(s => s.UserId).Should().BeEquivalentTo([_h.Gus.Id, _h.Viewer.Id], "a member whose role is enough gets no share");

        (await JsonAsync(await _h.As(_h.Gus).PostAsync($"/api/links/{token}/redeem", null), HttpStatusCode.OK)).GetProperty("access").GetString()
            .Should().Be("Comment", "redeeming again changes nothing");
        _h.Sharing.Shares.Should().HaveCount(2);

        foreach (var bad in new[] { "short", SecretTokens.Create(""), token[..42] + "!" })
        {
            var response = await _h.As(_h.Gus).PostAsync($"/api/links/{Uri.EscapeDataString(bad)}/redeem", null);
            (response.StatusCode, await ProblemTypeAsync(response)).Should().Be((HttpStatusCode.NotFound, "link-not-found"));
        }
    }

    [Fact]
    public async Task LoweringTheLink_DisconnectsItsHolders_WithUserIds()
    {
        var owner = _h.As(_h.Owner);
        var token = await LinkTokenAsync(owner, "Comment");
        await RedeemAsync(_h.Gus, token);
        await RedeemAsync(_h.Viewer, token);
        var at = _h.Clock.Freeze();

        (await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);

        _h.Collab.UserDisconnects.Should().ContainSingle().Which.DocumentId.Should().Be(_h.Doc.Id);
        _h.Collab.UserDisconnects[0].UserIds.Should().Equal(new[] { _h.Gus.Id, _h.Viewer.Id }.Order());
        _h.Collab.UserDisconnects[0].IssuedBefore.Should().Be(at);
        (await _h.As(_h.Gus).GetFromJsonAsync<JsonElement>($"/api/shared/documents/{_h.Doc.Id}")).GetProperty("access").GetString().Should().Be("View");
        (await LinkTokenAsync(owner, "View")).Should().Be(token, "the same link, lowered");

        // Raising it again gives nobody more until they redeem again; and calls nothing.
        (await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "Comment" })).StatusCode.Should().Be(HttpStatusCode.OK);
        _h.Collab.UserDisconnects.Should().HaveCount(1);
    }

    [Fact]
    public async Task RotatingTheLink_RevokesTheOldToken_AndEverythingItGave()
    {
        var owner = _h.As(_h.Owner);
        var token = await LinkTokenAsync(owner, "Comment");
        await RedeemAsync(_h.Gus, token);
        var at = _h.Clock.Freeze();

        var rotated = await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "Comment", rotate = true }), HttpStatusCode.OK);

        var newToken = rotated.GetProperty("url").GetString()!.Split('/').Last();
        newToken.Should().NotBe(token);
        rotated.GetProperty("redemptions").GetInt32().Should().Be(0);
        _h.Collab.UserDisconnects.Should().ContainSingle().Which.IssuedBefore.Should().Be(at);
        _h.Collab.UserDisconnects[0].UserIds.Should().Equal(_h.Gus.Id);
        (await _h.As(_h.Gus).GetAsync($"/api/shared/documents/{_h.Doc.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var old = await _h.As(_h.Gus).PostAsync($"/api/links/{token}/redeem", null);
        (old.StatusCode, await ProblemTypeAsync(old)).Should().Be((HttpStatusCode.NotFound, "link-not-found"));
        (await RedeemAsync(_h.Gus, newToken)).GetProperty("access").GetString().Should().Be("Comment");
        _h.Sharing.Links.Count(l => l.IsRevoked).Should().Be(1);
    }

    [Fact]
    public async Task RevokingTheLink_DisconnectsAndRemovesItsShares_AndIsIdempotent()
    {
        var owner = _h.As(_h.Owner);
        var token = await LinkTokenAsync(owner, "View");
        await RedeemAsync(_h.Gus, token);
        await RedeemAsync(_h.Tess, token);
        _h.Share(_h.Doc, _h.Uma, ShareAccess.View); // a Direct share stays
        var at = _h.Clock.Freeze();

        (await owner.DeleteAsync(_h.Url($"documents/{_h.Doc.Id}/link"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _h.Collab.UserDisconnects.Should().ContainSingle();
        _h.Collab.UserDisconnects[0].UserIds.Should().Equal(new[] { _h.Gus.Id, _h.Tess.Id }.Order());
        _h.Collab.UserDisconnects[0].IssuedBefore.Should().Be(at);
        _h.Sharing.Shares.Select(s => s.UserId).Should().Equal(_h.Uma.Id);
        (await _h.As(_h.Gus).PostAsync($"/api/links/{token}/redeem", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await owner.GetFromJsonAsync<JsonElement>(_h.Url($"documents/{_h.Doc.Id}/sharing"))).GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null);

        (await owner.DeleteAsync(_h.Url($"documents/{_h.Doc.Id}/link"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _h.Collab.UserDisconnects.Should().HaveCount(1, "nothing left to revoke");
    }

    [Fact]
    public async Task AnExpiredLink_OpensNothing_AndTheSweepDisconnectsAsOfItsExpiry()
    {
        var owner = _h.As(_h.Owner);
        var expiresAt = DateTimeOffset.UtcNow.AddDays(7);
        var link = await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "Comment", expiresAt }), HttpStatusCode.OK);
        link.GetProperty("expiresAt").GetDateTimeOffset().Should().BeCloseTo(expiresAt, TimeSpan.FromMilliseconds(1));
        var token = link.GetProperty("url").GetString()!.Split('/').Last();
        await RedeemAsync(_h.Gus, token);

        var now = DateTime.UtcNow;
        var expired = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, 678, DateTimeKind.Utc).AddMinutes(-1);
        ExpireAt(_h.Sharing.Links.Single(), expired);

        (await _h.As(_h.Gus).GetAsync($"/api/shared/documents/{_h.Doc.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "every read checks the link");
        var redeem = await _h.As(_h.Tess).PostAsync($"/api/links/{token}/redeem", null);
        (redeem.StatusCode, await ProblemTypeAsync(redeem)).Should().Be((HttpStatusCode.NotFound, "link-not-found"));
        (await _h.As(_h.Gus).GetFromJsonAsync<JsonElement>("/api/shared")).GetArrayLength().Should().Be(0);

        await SweepAsync();
        _h.Collab.UserDisconnects.Should().ContainSingle();
        _h.Collab.UserDisconnects[0].UserIds.Should().Equal(_h.Gus.Id);
        _h.Collab.UserDisconnects[0].IssuedBefore.Should().Be(new DateTimeOffset(expired, TimeSpan.Zero), "issuedBefore is expires_at");
        _h.Sharing.Links.Single().ExpiryProcessedAt.Should().NotBeNull();
        await SweepAsync();
        _h.Collab.UserDisconnects.Should().HaveCount(1, "a link is swept once");

        // Turning it on again makes a new link with a new token; the old one stays dead.
        var again = await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "View" }), HttpStatusCode.OK);
        again.GetProperty("url").GetString().Should().NotEndWith(token);
        (await _h.As(_h.Tess).PostAsync($"/api/links/{token}/redeem", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ReplacingAnExpiredLinkBeforeTheSweep_DisconnectsItsHolders()
    {
        var owner = _h.As(_h.Owner);
        var token = await LinkTokenAsync(owner, "View");
        await RedeemAsync(_h.Gus, token);
        ExpireAt(_h.Sharing.Links.Single(), DateTime.UtcNow.AddMinutes(-1));
        var at = _h.Clock.Freeze();

        (await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "View" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await SweepAsync();

        _h.Collab.UserDisconnects.Should().ContainSingle().Which.IssuedBefore.Should().Be(at, "the replacement did it, so the sweep doesn't again");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(366)]
    public async Task AnExpiryOutOfRange_Is422(int days)
    {
        var response = await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"),
            new { access = "View", expiresAt = DateTimeOffset.UtcNow.AddDays(days) });

        (response.StatusCode, await ProblemTypeAsync(response)).Should().Be((HttpStatusCode.UnprocessableEntity, "invalid-expiry"));
    }

    [Fact]
    public async Task AnEditLink_Is422()
    {
        var response = await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access = "Edit" });

        (response.StatusCode, await ProblemTypeAsync(response)).Should().Be((HttpStatusCode.UnprocessableEntity, "share-level-not-allowed"));
        _h.Sharing.Links.Should().BeEmpty();
    }

    [Fact]
    public async Task ALinkToATrashedDocumentOrAClosedWorkspace_IsNotFound()
    {
        var token = await LinkTokenAsync(_h.As(_h.Owner), "View");
        _h.Doc.MoveToTrash(DateTime.UtcNow);
        (await _h.As(_h.Gus).PostAsync($"/api/links/{token}/redeem", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _h.Doc.RestoreFromTrash(DateTime.UtcNow);
        _h.Acme.MarkDeleted(DateTime.UtcNow);
        (await _h.As(_h.Gus).PostAsync($"/api/links/{token}/redeem", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Redemptions_AreLimitedPerUser()
    {
        for (var i = 0; i < 30; i++)
            await _h.As(_h.Gus).PostAsync($"/api/links/{SecretTokens.Create("")}/redeem", null);

        (await _h.As(_h.Gus).PostAsync($"/api/links/{SecretTokens.Create("")}/redeem", null)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    // ---- leaving and "Shared with me" ----

    [Fact]
    public async Task AGuestLeaves_TheirSharesGo_AndTheirConnectionsClose()
    {
        _h.Share(_h.Doc, _h.Gus, ShareAccess.Comment);
        _h.Redeemed(_h.Link(_h.Doc, ShareAccess.View), _h.Gus);
        var at = _h.Clock.Freeze();

        (await _h.As(_h.Gus).DeleteAsync($"/api/shared/documents/{_h.Doc.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _h.Sharing.Shares.Should().BeEmpty();
        _h.Collab.Disconnects.Should().Equal((_h.Doc.Id, _h.Gus.Id, at));
        (await _h.As(_h.Gus).GetAsync($"/api/shared/documents/{_h.Doc.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Gus).DeleteAsync($"/api/shared/documents/{_h.Doc.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SharedWithMe_ListsWhatGuestsCanOpen_NewestFirst()
    {
        var second = _h.AddDocument(_h.Acme, _h.Roadmap, _h.Owner, "Second");
        var trashed = _h.AddDocument(_h.Acme, _h.Roadmap, _h.Owner, "Gone");
        _h.Redeemed(_h.Link(_h.Doc, ShareAccess.View), _h.Gus);
        _h.Clock.Now = DateTimeOffset.UtcNow.AddSeconds(1);
        _h.Share(second, _h.Gus, ShareAccess.Comment, by: _h.Member);
        _h.Share(trashed, _h.Gus, ShareAccess.Comment);
        trashed.MoveToTrash(DateTime.UtcNow);
        _h.Share(_h.Doc, _h.Viewer, ShareAccess.Comment); // a member's share isn't "shared with me"

        var gus = await _h.As(_h.Gus).GetFromJsonAsync<JsonElement>("/api/shared");
        gus.EnumerateArray().Select(d => (d.GetProperty("title").GetString(), d.GetProperty("access").GetString(), d.GetProperty("sharedBy").GetProperty("name").GetString()))
            .Should().Equal(("Second", "Comment", "Max"), ("Competitor brief", "View", "Olivia"));
        gus[0].GetProperty("workspaceName").GetString().Should().Be("Acme");
        gus.GetRawText().Should().NotContain(_h.Acme.Slug);

        (await _h.As(_h.Viewer).GetFromJsonAsync<JsonElement>("/api/shared")).GetArrayLength().Should().Be(0);
    }

    // ---- revocation plumbing ----

    [Fact]
    public async Task MoreThanAThousandHolders_DisconnectsTheWholeDocument()
    {
        await using var scope = _h.Factory.Services.CreateAsyncScope();
        var revocations = scope.ServiceProvider.GetRequiredService<ShareRevocations>();
        var at = _h.Clock.Freeze();

        await revocations.DisconnectUsersAsync(_h.Doc.Id, Enumerable.Range(0, 1001).Select(_ => Guid.NewGuid()).ToList(), at);
        await revocations.DisconnectUsersAsync(_h.Doc.Id, [], at);

        _h.Collab.UserDisconnects.Should().BeEmpty();
        _h.Collab.Disconnects.Should().Equal((_h.Doc.Id, (Guid?)null, at));
    }

    [Fact]
    public async Task ADisconnectTheCollabServiceMissed_IsRetriedInTheBackground_AndTheChangeStands()
    {
        var share = _h.Share(_h.Doc, _h.Tess, ShareAccess.Comment);
        _h.Collab.Failure = new CollabUnavailableException("The collab service can't be reached.");
        _h.Collab.FailuresLeft = 1;

        (await _h.As(_h.Owner).DeleteAsync(_h.Url($"document-shares/{share.Id}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _h.Sharing.Shares.Should().BeEmpty();
        _h.Factory.Services.GetRequiredService<CollabRetries>().Pending.Should().Be(1);
    }

    // ---- helpers ----

    private async Task<string> LinkTokenAsync(HttpClient owner, string access) =>
        (await JsonAsync(await owner.PutAsJsonAsync(_h.Url($"documents/{_h.Doc.Id}/link"), new { access }), HttpStatusCode.OK))
            .GetProperty("url").GetString()!.Split('/').Last();

    private async Task<JsonElement> RedeemAsync(Arxtic.Domain.Users.User user, string token) =>
        await JsonAsync(await _h.As(user).PostAsync($"/api/links/{token}/redeem", null), HttpStatusCode.OK);

    private async Task SweepAsync()
    {
        await using var scope = _h.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetServices<IScheduledSweep>().OfType<LinkExpirySweep>().Single().SweepAsync(CancellationToken.None);
    }

    private static async Task<(string Name, Dictionary<string, JsonElement> Claims)> TokenAsync(HttpClient client, string url)
    {
        var response = await JsonAsync(await client.PostAsync(url, null), HttpStatusCode.OK);
        return (response.GetProperty("documentName").GetString()!, CollabClaims(response));
    }
}
