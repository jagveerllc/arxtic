using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Infrastructure.Documents;
using Arxtic.Infrastructure.Users;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Contracts.Accounts;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Arxtic.Tests.Sharing.SharingHarness;

namespace Arxtic.Tests.Sharing;

/// <summary>
/// Sharing on a real, freshly migrated database (CONTRACTS C16.2, C16.6): the SQL behind guests, links and their
/// indexes, cascades, verified emails, and how a guest with no <c>workspaces</c> claim redeems a link
/// and uses <c>/api/shared/**</c>. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresSharingTests
{
    private static readonly string Acme = TestWorkspaces.TeamEntry();

    [PostgresFact]
    public async Task AGuest_RedeemsAndUsesTheSharedRoutes_ButNotTheWorkspaces()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database);
        var owner = Client(factory, "user|olivia", "Olivia", $"[{Acme}]");
        var document = await CreateDocumentAsync(owner, "acme");
        var token = await LinkTokenAsync(owner, "acme", document, "Comment");

        var guest = Client(factory, "user|gus", "Gus");
        var redeemed = await JsonAsync(await guest.PostAsync($"/api/links/{token}/redeem", null), HttpStatusCode.OK);
        (redeemed.GetProperty("access").GetString(), redeemed.GetProperty("url").GetString()).Should().Be(("Comment", $"/shared/d/{document}"));
        (await guest.GetFromJsonAsync<JsonElement>("/api/shared")).GetArrayLength().Should().Be(1);
        (await guest.GetFromJsonAsync<JsonElement>($"/api/shared/documents/{document}")).GetProperty("access").GetString().Should().Be("Comment");
        var collab = await JsonAsync(await guest.PostAsync($"/api/shared/documents/{document}/collab-token", null), HttpStatusCode.OK);
        CollabClaims(collab)["gst"].GetBoolean().Should().BeTrue();
        (await guest.GetAsync($"/api/workspaces/acme/documents/{document}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The shared workspace stops including Arxtic: every share in it answers 404.
        var excluded = Acme.Replace("\"arxtic\"", "\"chaox\"");
        (await Client(factory, "user|olivia", "Olivia", $"[{excluded}]").GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        (await guest.GetAsync($"/api/shared/documents/{document}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await guest.GetFromJsonAsync<JsonElement>("/api/shared")).GetArrayLength().Should().Be(0);
    }

    [PostgresFact]
    public async Task SharesAndLinks_CountGuests_KeepOneLiveLink_AndGoWithTheirDocument()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database);
        var owner = Client(factory, "user|olivia", "Olivia", $"[{Acme}]");
        var document = await CreateDocumentAsync(owner, "acme");
        var tess = Client(factory, "user|tess", "Tess", email: "Tess@Example.com", emailVerified: true);
        (await tess.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        (await database.TextAsync("""SELECT "EmailVerified"::text FROM "Users" WHERE "Sub" = 'user|tess'""")).Should().Be("true");

        // A verified email finds Tess, ignoring case, in SQL too.
        var candidates = await FindAsync(owner, $"/api/workspaces/acme/documents/{document}/share-candidates", "tess@example.COM");
        var tessId = candidates.EnumerateArray().Single().GetProperty("userId").GetGuid();
        (await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{document}/shares", new { userId = tessId, access = "View" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var token = await LinkTokenAsync(owner, "acme", document, "View");
        foreach (var (sub, name) in new[] { ("user|gus", "Gus"), ("user|uma", "Uma") })
            (await Client(factory, sub, name).PostAsync($"/api/links/{token}/redeem", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await GuestsAsync(owner, document)).Should().Be(3);

        // One live link of each kind per document: the database refuses a second.
        var second = () => database.ExecuteAsync($"""
            INSERT INTO document_links (id, document_id, workspace_id, kind, token, token_hash, access, show_citations, show_waiting, created_by_user_id, created_at, updated_at, settings_version)
            SELECT gen_random_uuid(), document_id, workspace_id, 'Signed', 'x', md5('x') || md5('y'), 'View', false, false, created_by_user_id, now(), now(), 1
            FROM document_links WHERE token_hash = {HashSql(token)}
            """);
        (await second.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);

        // Rotating revokes the row (kept, so the token is never reused) and removes its shares.
        var rotated = await JsonAsync(await owner.PutAsJsonAsync($"/api/workspaces/acme/documents/{document}/link", new { access = "View", rotate = true }),
            HttpStatusCode.OK);
        (await database.ScalarAsync("SELECT count(*) FROM document_links WHERE revoked_at IS NOT NULL")).Should().Be(1);
        (await database.ScalarAsync("SELECT count(*) FROM document_shares WHERE source = 'Link'")).Should().Be(0);
        (await GuestsAsync(owner, document)).Should().Be(1, "Tess's Direct share stays");

        // An expired link's shares count for nothing, and the sweep marks it once.
        var newToken = rotated.GetProperty("url").GetString()!.Split('/').Last();
        (await Client(factory, "user|gus", "Gus").PostAsync($"/api/links/{newToken}/redeem", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await GuestsAsync(owner, document)).Should().Be(2);
        await database.ExecuteAsync("UPDATE document_links SET expires_at = now() - interval '1 minute' WHERE revoked_at IS NULL");
        (await GuestsAsync(owner, document)).Should().Be(1);
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetServices<IScheduledSweep>().OfType<LinkExpirySweep>().Single().SweepAsync(CancellationToken.None);
        (await database.ScalarAsync("SELECT count(*) FROM document_links WHERE expiry_processed_at IS NOT NULL")).Should().Be(1);

        // The collab service's person-suggestion rows carry a user id (C20.3).
        await database.ExecuteAsync($"""
            INSERT INTO document_applied_changes (document_id, change_id, kind, mode, applied_at, user_id)
            VALUES ('{document}', gen_random_uuid(), 'PersonSuggestion', NULL, now(), '{tessId}')
            """);

        // A permanent delete takes the shares, links and applied changes with the document.
        (await owner.DeleteAsync($"/api/workspaces/acme/documents/{document}")).EnsureSuccessStatusCode();
        (await GuestsAsync(owner, document)).Should().Be(1, "trashing keeps the shares");
        (await owner.DeleteAsync($"/api/workspaces/acme/documents/{document}?permanent=true")).EnsureSuccessStatusCode();
        foreach (var table in new[] { "document_shares", "document_links", "document_applied_changes" })
            (await database.ScalarAsync($"SELECT count(*) FROM {table}")).Should().Be(0, table);
    }

    [PostgresFact]
    public async Task ALinksToken_IsStoredSealed_FoundByItsHash()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database);
        var owner = Client(factory, "user|olivia", "Olivia", $"[{Acme}]");
        var document = await CreateDocumentAsync(owner, "acme");
        var token = await LinkTokenAsync(owner, "acme", document, "View");
        var linkId = Guid.Parse((await database.TextAsync($"SELECT id::text FROM document_links WHERE token_hash = {HashSql(token)}"))!);
        (await database.TextAsync($"SELECT token_hash FROM document_links WHERE id = '{linkId}'")).Should().Be(SecretTokens.Hash(token));
        async Task<string> Stored() => (await database.TextAsync($"SELECT token FROM document_links WHERE id = '{linkId}'"))!;
        (await Stored()).Should().NotContain(token, "a copy of the database opens nothing");
        async Task<string?> Shown() =>
            (await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/documents/{document}/sharing")).GetProperty("link").GetProperty("url").GetString();
        (await Shown()).Should().EndWith($"/l/{token}", "the share dialog shows the URL again");
        (await Client(factory, "user|gus", "Gus").PostAsync($"/api/links/{token}/redeem", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Sealed with a secret the server no longer has: the link still opens, and the dialog can't show it.
        var lost = TestCredentials.App(TestCredentials.OtherSecret).Seal(StoredSecrets.DocumentLink, linkId, token);
        await database.ExecuteAsync($"UPDATE document_links SET token = '{lost}' WHERE id = '{linkId}'");
        (await Shown()).Should().BeNull();
        (await Client(factory, "user|uma", "Uma").PostAsync($"/api/links/{token}/redeem", null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [PostgresFact]
    public async Task ConcurrentRedemptions_WriteOneShare()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database);
        var owner = Client(factory, "user|olivia", "Olivia", $"[{Acme}]");
        var document = await CreateDocumentAsync(owner, "acme");
        var token = await LinkTokenAsync(owner, "acme", document, "Comment");
        var gus = Client(factory, "user|gus", "Gus");
        (await gus.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => gus.PostAsync($"/api/links/{token}/redeem", null)));

        responses.Select(r => r.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK, "the workspace's sharing lock serialises them");
        (await database.ScalarAsync("SELECT count(*) FROM document_shares")).Should().Be(1);
    }

    [PostgresFact]
    public async Task Invitations_AreAcceptedOnce_AndGoWithTheirTimeTheirSenderAndTheirDocument()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database);
        var owner = Client(factory, "user|olivia", "Olivia", $"[{Acme}]");
        var document = await CreateDocumentAsync(owner, "acme");
        async Task InviteAsync(string address) => (await owner.PostAsJsonAsync(
            $"/api/workspaces/acme/documents/{document}/invitations", new { address, access = "View" })).StatusCode.Should().Be(HttpStatusCode.Created);
        Task<long> CountAsync() => database.ScalarAsync("SELECT count(*) FROM document_invitations");

        await InviteAsync("Gus@example.com");
        await InviteAsync("gus@example.com");
        (await CountAsync()).Should().Be(1, "one for each address");
        var gus = Client(factory, "user|gus", "Gus", email: "gus@example.COM", emailVerified: true);
        (await gus.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        var accepted = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => gus.PostAsync($"/api/shared/documents/{document}/accept-invitation", null)));
        accepted.Select(r => r.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
        (await database.ScalarAsync("SELECT count(*) FROM document_shares WHERE source = 'Direct'")).Should().Be(1);
        (await CountAsync()).Should().Be(0);

        await InviteAsync("over@example.com");
        await database.ExecuteAsync("UPDATE document_invitations SET expires_at = now() - interval '1 minute'");
        await InviteAsync("open@example.com");
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetServices<IScheduledSweep>().OfType<LinkExpirySweep>().Single().SweepAsync(CancellationToken.None);
        (await database.TextAsync("SELECT string_agg(address, ',') FROM document_invitations")).Should().Be("open@example.com");

        (await owner.DeleteAsync($"/api/workspaces/acme/documents/{document}")).EnsureSuccessStatusCode();
        (await CountAsync()).Should().Be(1, "it is only in the trash");
        (await owner.DeleteAsync($"/api/workspaces/acme/documents/{document}?permanent=true")).EnsureSuccessStatusCode();
        (await CountAsync()).Should().Be(0);

        document = await CreateDocumentAsync(owner, "acme");
        await InviteAsync("later@example.com");
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IAccountEraser>().EraseAsync("user|olivia", CancellationToken.None);
        (await CountAsync()).Should().Be(0, "whoever sent it is gone");
    }

    [PostgresFact]
    public async Task APublicPage_FollowsTheStoredState_AndItsImageAndSignedUrlsLoadFromTheDatabase()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = new FakeCollabClient();
        await using var factory = Factory(database, collab);
        var owner = Client(factory, "user|olivia", "Olivia", $"[{Acme}]");
        var document = await CreateDocumentAsync(owner, "acme");
        var file = Guid.NewGuid();
        await database.ExecuteAsync($"""
            INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
            VALUES ('{document}', 'state-1', '{"{"}"v":1,"files":["{file}"]{"}"}', 'm', 't', to_tsvector('simple', 't'), '{"{}"}', 1, now());
            INSERT INTO document_files (id, workspace_id, document_id, name, content_type, size_bytes, bytes, created_by_user_id, created_at)
            SELECT '{file}', workspace_id, NULL, 'chart.png', 'image/png', 3, '\x010203', created_by_user_id, now() FROM documents WHERE id = '{document}';
            """);
        collab.Renders[document] = new CollabRender(JsonDocument.Parse($$$"""{"type":"doc","content":[{"type":"image","attrs":{"fileId":"{{{file}}}"}}]}""").RootElement, "r1", "state-1");
        var token = (await JsonAsync(await owner.PutAsJsonAsync($"/api/workspaces/acme/documents/{document}/public-page", new { }), HttpStatusCode.OK))
            .GetProperty("url").GetString()!.Split('/').Last();
        var reader = factory.CreateClient();

        (await reader.GetAsync($"/api/public/{token}")).Headers.ETag!.Tag.Should().StartWith("\"r1.1.");
        (await reader.GetAsync($"/api/public/{token}")).StatusCode.Should().Be(HttpStatusCode.OK);
        collab.Calls.Count(c => c.StartsWith("render ")).Should().Be(1, "the stored state_hash is unchanged");
        await database.ExecuteAsync($"UPDATE document_projections SET state_hash = 'state-2' WHERE document_id = '{document}'");
        (await reader.GetAsync($"/api/public/{token}")).StatusCode.Should().Be(HttpStatusCode.OK);
        collab.Calls.Count(c => c.StartsWith("render ")).Should().Be(2);

        // The live renderer still returned state-1 after the stored projection advanced.
        // That response must not be cached under state-2. The matching render may be reused.
        collab.Renders[document] = collab.Renders[document] with { RenderHash = "r2", StateHash = "state-2" };
        (await reader.GetAsync($"/api/public/{token}")).Headers.ETag!.Tag.Should().StartWith("\"r2.1.");
        (await reader.GetAsync($"/api/public/{token}")).Headers.ETag!.Tag.Should().StartWith("\"r2.1.");
        collab.Calls.Count(c => c.StartsWith("render ")).Should().Be(3);

        var image = await reader.GetAsync($"/api/public/{token}/files/{file}");
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        (await image.Content.ReadAsByteArrayAsync()).Should().Equal(1, 2, 3);

        var signed = await JsonAsync(await owner.PostAsJsonAsync("/api/workspaces/acme/files/sign", new { fileIds = new[] { file } }), HttpStatusCode.OK);
        var url = signed.GetProperty("urls").GetProperty(file.ToString()).GetString()!;
        (await reader.GetByteArrayAsync(url)).Should().Equal(1, 2, 3);

        // A guest reads it through the document: its content shows the file.
        var guest = Client(factory, "user|gwen", "Gwen");
        (await guest.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        var gwenId = (await database.TextAsync("""SELECT "Id"::text FROM "Users" WHERE "Sub" = 'user|gwen'"""))!;
        (await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{document}/shares", new { userId = gwenId, access = "View" })).EnsureSuccessStatusCode();
        (await guest.GetAsync($"/api/shared/documents/{document}/files/{file}")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await owner.DeleteAsync($"/api/workspaces/acme/documents/{document}/public-page")).EnsureSuccessStatusCode();
        (await reader.GetAsync($"/api/public/{token}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await reader.GetAsync($"/api/public/{token}/files/{file}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [PostgresFact]
    public async Task OnlySupportCanVerifyAPageByDocumentId_AndOnlyWhileItIsPublic()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = new FakeCollabClient();
        var key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using var factory = new ArxticApiFactory(new()
        {
            ["ConnectionStrings:Database"] = database.ConnectionString,
            ["Database:Migrate"] = "startup",
            ["App:Role"] = "api",
            ["Collab:TokenSecret"] = TokenSecret,
            ["App:SigningSecret"] = TestCredentials.Secret,
            ["AdministrationSupport:Enabled"] = "true",
            ["AdministrationSupport:Origin"] = "https://support.example.test",
            ["AdministrationSupport:ServiceKey"] = key,
            ["AdministrationSupport:ItemKinds:0"] = "page"
        }, services => services.AddSingleton<ICollabClient>(collab), inMemoryUsers: false);
        factory.Accounts.Independent = input => input.GetProperty("subject").GetString() == "user|reviewer" &&
            input.GetProperty("workspaceId").GetString() == "ws_acme";

        var owner = Client(factory, "user|olivia", "Olivia", $"[{Acme}]");
        var document = await CreateDocumentAsync(owner, "acme");
        collab.Renders[document] = new CollabRender(JsonDocument.Parse("""
            {"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"Private test marker"}]}]}
            """).RootElement, "render-1");
        const string route = "/internal/support/v1/arxtic/verify-item";
        var page = $"/api/workspaces/acme/documents/{document}/public-page";
        var body = new { kind = "page", itemId = document, reviewer = "user|reviewer" };
        using var support = factory.CreateClient();
        support.DefaultRequestHeaders.Add("X-Instance-Key", key);
        async Task<HttpStatusCode> VerifyAsync() => (await support.PostAsJsonAsync(route, body)).StatusCode;

        (await VerifyAsync()).Should().Be(HttpStatusCode.NotFound);
        await LinkTokenAsync(owner, "acme", document, "View");
        (await VerifyAsync()).Should().Be(HttpStatusCode.NotFound, "an invitation link does not publish a page");
        var token = (await JsonAsync(await owner.PutAsJsonAsync(page, new { }), HttpStatusCode.OK))
            .GetProperty("url").GetString()!.Split('/').Last();
        using var reader = Client(factory, body.reviewer, "Reviewer");
        (await reader.PostAsJsonAsync(route, body)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await reader.PostAsJsonAsync("/api/reports", new { kind = "page", id = document, category = "spam" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "public reports still require a live page token");
        (await support.PostAsJsonAsync(route, body with { reviewer = "user|olivia" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        var result = await JsonAsync(await support.PostAsJsonAsync(route, body), HttpStatusCode.OK);
        result.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("kind", "itemId", "version", "author");
        result.GetProperty("itemId").GetGuid().Should().Be(document);
        result.GetProperty("version").GetString().Should().NotBeNullOrWhiteSpace();
        result.GetProperty("author").GetString().Should().Be("workspace/ws_acme");
        result.GetRawText().Should().NotContain(token).And.NotContain("Private test marker");

        await database.ExecuteAsync($"UPDATE documents SET page_hidden_at = now() WHERE id = '{document}'");
        (await VerifyAsync()).Should().Be(HttpStatusCode.NotFound);
        await database.ExecuteAsync($"UPDATE documents SET page_hidden_at = NULL WHERE id = '{document}'");
        (await VerifyAsync()).Should().Be(HttpStatusCode.OK);
        (await owner.DeleteAsync(page)).EnsureSuccessStatusCode();
        (await VerifyAsync()).Should().Be(HttpStatusCode.NotFound);
    }

    [PostgresFact]
    public async Task AReportedPage_IsCopiedForTheModerators_AndStaysClosedUntilTheyShowItAgain()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = new FakeCollabClient();
        await using var factory = Factory(database, collab);
        var owner = Client(factory, "user|olivia", "Olivia", $"[{Acme}]");
        var document = await CreateDocumentAsync(owner, "acme");
        var file = Guid.NewGuid();
        await database.ExecuteAsync($"""
            INSERT INTO document_files (id, workspace_id, document_id, name, content_type, size_bytes, bytes, created_by_user_id, created_at)
            SELECT '{file}', workspace_id, NULL, 'chart.png', 'image/png', 3, '\x010203', created_by_user_id, now() FROM documents WHERE id = '{document}';
            """);
        collab.Renders[document] = new CollabRender(JsonDocument.Parse($$$"""
            {"type":"doc","content":[
              {"type":"heading","content":[{"type":"text","text":"Your account is locked"}]},
              {"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[
                {"type":"text","text":"Ask "},{"type":"mention","attrs":{"kind":"user","id":"1","label":"Olivia"}},{"type":"text","text":" or "},
                {"type":"text","text":"sign in","marks":[{"type":"link","attrs":{"href":"https://bank.example.net/p/hidden-link?access=private#secret"}}]}]}]}]},
              {"type":"mermaid","attrs":{"source":"graph TD"}},
              {"type":"whiteboard","attrs":{"scene":"{\"v\":1,\"h\":300,\"items\":[{\"id\":\"a\",\"k\":\"note\",\"t\":\"Hurry\"},{\"id\":\"b\",\"k\":\"rect\"}]}"}},
              {"type":"image","attrs":{"fileId":"{{{file}}}","alt":"The bank"}}]}
            """).RootElement, "r1");
        var pagePath = $"/api/workspaces/acme/documents/{document}/public-page";
        async Task<string> PublishAsync() =>
            (await JsonAsync(await owner.PutAsJsonAsync(pagePath, new { }), HttpStatusCode.OK)).GetProperty("url").GetString()!.Split('/').Last();
        async Task DecideAsync(string kind, string id, bool hidden)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IReportableContent>()
                .SetHiddenAsync(new ReportDecision(1, kind, id, null, hidden, DateTimeOffset.UtcNow), CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<UsersDbContext>().SaveChangesAsync();
        }
        var token = await PublishAsync();
        var visitor = factory.CreateClient();
        async Task<HttpStatusCode> OpenAsync(string address) => (await visitor.GetAsync($"/api/public/{address}")).StatusCode;

        // Whoever sees the page reports it by its address. The moderators get what it says and shows.
        var reader = Client(factory, "user|gus", "Gus");
        var report = new { kind = "page", id = token, category = "spam" };
        (await visitor.PostAsJsonAsync("/api/reports", report)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await reader.PostAsJsonAsync("/api/reports", report with { id = SecretTokens.Create("") })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await reader.PostAsJsonAsync("/api/reports", report)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var item = factory.Accounts.Requests.Single(r => r.Line == "POST /v1/reports").Body.GetProperty("item");
        item.GetProperty("id").GetString().Should().Be(document.ToString(), "the page keeps it when it is published again");
        item.GetProperty("url").GetString().Should().Be("https://arxtic.example.com");
        item.GetRawText().Should().NotContain(token).And.NotContain("hidden-link");
        item.GetProperty("author").GetProperty("workspaceId").GetString().Should().Be("ws_acme");
        item.GetProperty("title").GetString().Should().Be("Competitor brief");
        item.GetProperty("text").GetString().Should().Be(
            "Your account is locked\nAsk Olivia or sign in (https://bank.example.net)\ngraph TD\nHurry\nThe bank");
        item.GetProperty("images")[0].GetProperty("data").GetBytesFromBase64().Should().Equal(1, 2, 3);

        using var before = await visitor.GetAsync($"/api/public/{token}");
        await DecideAsync("page", $"{document}", hidden: true);
        using var conditional = new HttpRequestMessage(HttpMethod.Get, $"/api/public/{token}");
        conditional.Headers.IfNoneMatch.Add(before.Headers.ETag!);
        (await visitor.SendAsync(conditional)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await OpenAsync(token)).Should().Be(HttpStatusCode.NotFound);
        (await visitor.GetAsync($"/api/public/{token}/files/{file}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/documents/{document}/sharing")).GetProperty("pageHidden").GetBoolean().Should().BeTrue();
        (await owner.DeleteAsync(pagePath)).EnsureSuccessStatusCode();
        token = await PublishAsync();
        (await OpenAsync(token)).Should().Be(HttpStatusCode.NotFound, "publishing it again doesn't get around the decision");
        await DecideAsync("page", $"{document}", hidden: false);
        (await OpenAsync(token)).Should().Be(HttpStatusCode.OK);

        // A decision about the Team closes all of its pages, and it publishes nothing new.
        await DecideAsync("profile", "ws_acme", hidden: true);
        (await OpenAsync(token)).Should().Be(HttpStatusCode.NotFound);
        var localHold = await owner.PutAsJsonAsync(pagePath, new { });
        (localHold.StatusCode, await ProblemTypeAsync(localHold)).Should().Be((HttpStatusCode.Forbidden, "profile-hidden"));
        await DecideAsync("profile", "ws_acme", hidden: false);
        factory.Accounts.Hidden.Add("ws_acme");
        var refused = await owner.PutAsJsonAsync(pagePath, new { });
        (refused.StatusCode, await ProblemTypeAsync(refused)).Should().Be((HttpStatusCode.Forbidden, "profile-hidden"));
        factory.Accounts.Hidden.Remove("ws_acme");
        (await OpenAsync(token)).Should().Be(HttpStatusCode.OK);
        await DecideAsync("page", "not an ID of this app", hidden: true);

        // An old replica must not make a restricted page or its publisher visible after losing a cursor race.
        const string feed = "report-decisions";
        await using var older = factory.Services.CreateAsyncScope();
        var stale = older.ServiceProvider.GetRequiredService<UsersDbContext>();
        var start = await stale.FindAsync<FeedCursor>(feed);
        if (start == null)
        {
            start = stale.Add(new FeedCursor { Feed = feed }).Entity;
            await stale.SaveChangesAsync();
        }
        await using var newer = factory.Services.CreateAsyncScope();
        var current = newer.ServiceProvider.GetRequiredService<UsersDbContext>();
        (await current.FindAsync<FeedCursor>(feed))!.Position = start.Position + 2;
        foreach (var (kind, target) in new[] { ("profile", "ws_acme"), ("page", document.ToString()) })
        {
            await newer.ServiceProvider.GetRequiredService<IReportableContent>().SetHiddenAsync(
                new ReportDecision(3, kind, target, null, true, DateTimeOffset.UtcNow), default);
            await older.ServiceProvider.GetRequiredService<IReportableContent>().SetHiddenAsync(
                new ReportDecision(2, kind, target, null, false, DateTimeOffset.UtcNow), default);
        }
        await current.SaveChangesAsync();
        start.Position++;
        await FluentActions.Invoking(() => stale.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        (await OpenAsync(token)).Should().Be(HttpStatusCode.NotFound);
        await DecideAsync("page", document.ToString(), hidden: false);
        (await OpenAsync(token)).Should().Be(HttpStatusCode.NotFound, "the separate publisher hold still applies");
        (await visitor.GetAsync($"/api/public/{token}/files/{file}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await DecideAsync("profile", "ws_acme", hidden: false);
        (await OpenAsync(token)).Should().Be(HttpStatusCode.OK);
    }

    [PostgresFact]
    public async Task Groups_FanOutInSql_CountGuests_AndCascadeWithTheirGroupAndDocument()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database);
        var owner = Client(factory, "user|olivia", "Olivia", $"[{Acme}]");
        var document = await CreateDocumentAsync(owner, "acme");
        var second = await CreateDocumentAsync(owner, "acme");
        var people = new List<Guid>();
        foreach (var (sub, name) in new[] { ("user|gus", "Gus"), ("user|uma", "Uma") })
        {
            (await Client(factory, sub, name).GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
            people.Add(Guid.Parse((await database.TextAsync($"""SELECT "Id"::text FROM "Users" WHERE "Sub" = '{sub}'"""))!));
        }

        var group = (await JsonAsync(await owner.PostAsJsonAsync("/api/workspaces/acme/groups", new { name = "Agency" }), HttpStatusCode.Created))
            .GetProperty("id").GetGuid();
        foreach (var person in people)
            await JsonAsync(await owner.PutAsync($"/api/workspaces/acme/groups/{group}/members/{person}", null), HttpStatusCode.OK);
        var taken = await owner.PostAsJsonAsync("/api/workspaces/acme/groups", new { name = "AGENCY" });
        taken.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // A Direct share and a Group share of the same person and document live side by side.
        await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{document}/shares", new { userId = people[0], access = "View" }),
            HttpStatusCode.Created);
        var groupShare = (await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{document}/group-shares",
            new { groupId = group, access = "Comment" }), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{second}/group-shares", new { groupId = group, access = "View" }),
            HttpStatusCode.Created);
        (await database.ScalarAsync("SELECT count(*) FROM document_shares WHERE source = 'Group'")).Should().Be(4);
        (await GuestsAsync(owner, document)).Should().Be(2);
        (await Client(factory, "user|gus", "Gus").GetFromJsonAsync<JsonElement>($"/api/shared/documents/{document}"))
            .GetProperty("access").GetString().Should().Be("Comment", "the higher of his Direct and Group shares");
        var sharing = await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/documents/{document}/sharing");
        (sharing.GetProperty("shares").GetArrayLength(), sharing.GetProperty("groups").GetArrayLength()).Should().Be((1, 1));

        // One Group share per person and group share: the database refuses a second.
        var duplicate = () => database.ExecuteAsync($"""
            INSERT INTO document_shares (id, document_id, workspace_id, user_id, access, source, group_share_id, created_by_user_id, created_at, updated_at)
            SELECT gen_random_uuid(), document_id, workspace_id, user_id, access, source, group_share_id, created_by_user_id, now(), now()
            FROM document_shares WHERE group_share_id = '{groupShare}' LIMIT 1
            """);
        (await duplicate.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);

        // Lowering, then the document going: its group share and Group shares go with it.
        (await JsonAsync(await owner.PutAsJsonAsync($"/api/workspaces/acme/document-group-shares/{groupShare}", new { access = "View" }), HttpStatusCode.OK))
            .GetProperty("access").GetString().Should().Be("View");
        (await database.ScalarAsync($"SELECT count(*) FROM document_shares WHERE group_share_id = '{groupShare}' AND access = 'View'")).Should().Be(2);
        await database.ExecuteAsync($"DELETE FROM documents WHERE id = '{document}'");
        (await database.ScalarAsync("SELECT count(*) FROM document_group_shares")).Should().Be(1);
        (await database.ScalarAsync("SELECT count(*) FROM document_shares WHERE source = 'Group'")).Should().Be(2);

        // A member leaving the group loses its shares; the group going takes the rest.
        (await owner.DeleteAsync($"/api/workspaces/acme/groups/{group}/members/{people[1]}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await database.ScalarAsync("SELECT count(*) FROM document_shares WHERE source = 'Group'")).Should().Be(1);
        (await JsonAsync(await owner.GetAsync($"/api/workspaces/acme/groups/{group}"), HttpStatusCode.OK))
            .GetProperty("documentCount").GetInt32().Should().Be(1);
        (await owner.DeleteAsync($"/api/workspaces/acme/groups/{group}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        foreach (var table in new[] { "share_groups", "share_group_members", "document_group_shares" })
            (await database.ScalarAsync($"SELECT count(*) FROM {table}")).Should().Be(0, table);
        (await database.ScalarAsync("SELECT count(*) FROM document_shares")).Should().Be(0, "Gus's Direct share went with the first document");
    }

    private static async Task<int> GuestsAsync(HttpClient owner, Guid document) =>
        (await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/documents/{document}/sharing"))
            .GetProperty("guests").GetProperty("count").GetInt32();

    private static async Task<Guid> CreateDocumentAsync(HttpClient owner, string slug)
    {
        var project = await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/{slug}/projects", new { name = "Roadmap" }), HttpStatusCode.OK);
        var created = await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/{slug}/documents",
            new { projectId = project.GetProperty("id").GetGuid(), title = "Competitor brief" }), HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    /// <summary>The migration's hash of a token, in SQL: it must equal <see cref="SecretTokens.Hash"/>.</summary>
    private static string HashSql(string token) => $"encode(sha256(convert_to('{token}', 'UTF8')), 'hex')";

    private static async Task<string> LinkTokenAsync(HttpClient owner, string slug, Guid document, string access) =>
        (await JsonAsync(await owner.PutAsJsonAsync($"/api/workspaces/{slug}/documents/{document}/link", new { access }), HttpStatusCode.OK))
            .GetProperty("url").GetString()!.Split('/').Last();

    private static HttpClient Client(ArxticApiFactory factory, string sub, string name, string? workspaces = "[]", string? email = null,
        bool emailVerified = false) =>
        OidcTestTokens.Client(factory, OidcTestTokens.Token(sub, workspaces, name: name, emailVerified: emailVerified, email: email));

    private static ArxticApiFactory Factory(TemporaryDatabase database, FakeCollabClient? collab = null) =>
        new(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup",
                ["Collab:TokenSecret"] = TokenSecret,
                ["App:SigningSecret"] = TestCredentials.Secret
            },
            services => services.AddSingleton<ICollabClient>(collab ?? new FakeCollabClient()),
            inMemoryUsers: false);
}
