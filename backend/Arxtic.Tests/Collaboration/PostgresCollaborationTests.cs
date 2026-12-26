using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Arxtic.Application.Collaboration;
using Arxtic.Application.Collaboration.Mentions;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.Pipeline.Sweeps;
using Arxtic.Domain;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Infrastructure.Collaboration;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Collaboration;

/// <summary>
/// Comments, mentions, notifications and people's suggestions on a real, freshly migrated database: the thread routes
/// end to end, keyset paging, the xmin race between a reply and a resolve, the stored projections' <c>threads</c> and
/// <c>mentions</c> read with SQL, the mention sweep's cursor and claims, notification subjects, people's suggestions'
/// queries, and the permanent delete path. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresCollaborationTests
{
    [PostgresFact]
    public async Task Threads_RoundTrip_ThroughTheApi_AndAPermanentDeleteRemovesThem()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var block = api.Collab.BlockWith(api.Document, "Starter");

        var started = await api.Alice.PostAsJsonAsync($"/api/workspaces/acme/documents/{api.Document}/comments", new
        {
            anchor = new { start = new { block, offset = 0 }, end = new { block, offset = 7 }, quote = "Starter" },
            body = "Is this right?"
        });
        started.StatusCode.Should().Be(HttpStatusCode.Created, await started.Content.ReadAsStringAsync());
        var thread = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var reply = await api.Alice.PostAsJsonAsync($"/api/workspaces/acme/comment-threads/{thread}/replies", new { body = "Yes." });
        reply.StatusCode.Should().Be(HttpStatusCode.Created);
        var comment = (await reply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await api.Alice.PutAsJsonAsync($"/api/workspaces/acme/comments/{comment}", new { body = "Yes, checked." })).EnsureSuccessStatusCode();
        (await api.Alice.PostAsync($"/api/workspaces/acme/comment-threads/{thread}/resolve", null)).EnsureSuccessStatusCode();

        var listed = await api.Alice.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/documents/{api.Document}/comments?status=Resolved");
        var view = listed.GetProperty("items").EnumerateArray().Single();
        view.GetProperty("anchor").GetProperty("blocks").EnumerateArray().Single().GetString().Should().Be(block);
        view.GetProperty("comments").EnumerateArray().Select(c => c.GetProperty("body").GetString()).Should().Equal("Is this right?", "Yes, checked.");
        (await database.TextAsync($"SELECT anchor_blocks::text FROM comment_threads WHERE id = '{thread}'")).Should().Be($"[\"{block}\"]");

        (await api.Alice.DeleteAsync($"/api/workspaces/acme/documents/{api.Document}")).EnsureSuccessStatusCode();
        (await api.Alice.DeleteAsync($"/api/workspaces/acme/documents/{api.Document}?permanent=true")).EnsureSuccessStatusCode();

        (await database.ScalarAsync("SELECT count(*) FROM comment_threads")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM comments")).Should().Be(0, "comments go with their thread");
    }

    [PostgresFact]
    public async Task Pages_FollowTheKeyset_WithTiesInActivityTime()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var at = DateTime.SpecifyKind(DateTime.UtcNow.AddHours(-1), DateTimeKind.Utc);
        await using (var scope = api.Factory.Services.CreateAsyncScope())
        {
            var comments = scope.ServiceProvider.GetRequiredService<ICommentRepository>();
            for (var i = 0; i < 150; i++)
            {
                // Pairs share an activity time, so the page boundary falls inside a tie.
                var thread = CommentThread.Start(Guid.NewGuid(), api.Workspace, api.Document, api.AliceId, false, null, null, at.AddMinutes(-(i / 2)));
                thread.AddComment(api.AliceId, $"#{i}", at.AddMinutes(-(i / 2)));
                await comments.AddThreadAsync(thread);
            }
            await comments.SaveChangesAsync();
        }

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await api.Alice.GetFromJsonAsync<JsonElement>(
                $"/api/workspaces/acme/documents/{api.Document}/comments?limit=99" + (cursor is null ? "" : $"&cursor={cursor}"));
            page.GetProperty("items").EnumerateArray().Should().AllSatisfy(t => t.GetProperty("comments").GetArrayLength().Should().Be(1));
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        seen.Should().HaveCount(150).And.OnlyHaveUniqueItems();
    }

    [PostgresFact]
    public async Task Reactions_AreStoredOncePerPerson_AndGoWithTheirComment_AndAssignmentsPersist()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var thread = await api.ThreadAsync("Is this right?");
        var reply = await api.Alice.PostAsJsonAsync($"/api/workspaces/acme/comment-threads/{thread}/replies", new { body = "Yes." });
        var comment = (await reply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        // Two people adding the same reaction at once, and one person adding it twice, store one row each.
        await Task.WhenAll(
            api.Alice.PutAsync($"/api/workspaces/acme/comments/{comment}/reactions/thumbs-up", null),
            api.Alice.PutAsync($"/api/workspaces/acme/comments/{comment}/reactions/thumbs-up", null));
        (await api.Alice.PutAsync($"/api/workspaces/acme/comments/{comment}/reactions/heart", null)).EnsureSuccessStatusCode();
        (await database.ScalarAsync($"SELECT count(*) FROM comment_reactions WHERE comment_id = '{comment}'")).Should().Be(2);

        var listed = await api.Alice.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/documents/{api.Document}/comments");
        var reactions = listed.GetProperty("items").EnumerateArray().Single().GetProperty("comments")[1].GetProperty("reactions");
        reactions.EnumerateArray().Select(r => (r.GetProperty("reaction").GetString(), r.GetProperty("count").GetInt32(), r.GetProperty("reacted").GetBoolean()))
            .Should().Equal(("thumbs-up", 1, true), ("heart", 1, true));

        var assigned = await api.Alice.PutAsJsonAsync($"/api/workspaces/acme/comment-threads/{thread}/assignee", new { userId = api.AliceId });
        assigned.StatusCode.Should().Be(HttpStatusCode.OK, await assigned.Content.ReadAsStringAsync());
        (await database.TextAsync($"SELECT assigned_to_user_id::text FROM comment_threads WHERE id = '{thread}'")).Should().Be(api.AliceId.ToString());
        var view = (await api.Alice.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/documents/{api.Document}/comments")).GetProperty("items").EnumerateArray().Single();
        view.GetProperty("assignee").GetProperty("id").GetGuid().Should().Be(api.AliceId);

        // A deleted comment loses its reactions; deleting the document takes the rest with the comments.
        (await api.Alice.DeleteAsync($"/api/workspaces/acme/comments/{comment}")).EnsureSuccessStatusCode();
        (await database.ScalarAsync($"SELECT count(*) FROM comment_reactions WHERE comment_id = '{comment}'")).Should().Be(0);
        var first = (await database.TextAsync($"SELECT id::text FROM comments WHERE thread_id = '{thread}' ORDER BY created_at LIMIT 1"))!;
        (await api.Alice.PutAsync($"/api/workspaces/acme/comments/{first}/reactions/eyes", null)).EnsureSuccessStatusCode();
        (await api.Alice.DeleteAsync($"/api/workspaces/acme/documents/{api.Document}")).EnsureSuccessStatusCode();
        (await api.Alice.DeleteAsync($"/api/workspaces/acme/documents/{api.Document}?permanent=true")).EnsureSuccessStatusCode();
        (await database.ScalarAsync("SELECT count(*) FROM comment_reactions")).Should().Be(0, "reactions go with their comment");
    }

    [PostgresFact]
    public async Task AReplyThatMeetsAResolve_IsSavedOnTheNewerThread_AndReopensIt()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var thread = await api.ThreadAsync("Start");

        await using var replying = api.Factory.Services.CreateAsyncScope();
        await using var resolving = api.Factory.Services.CreateAsyncScope();
        var mine = await replying.ServiceProvider.GetRequiredService<ICommentRepository>().GetThreadAsync(thread);
        var theirs = await resolving.ServiceProvider.GetRequiredService<ICommentRepository>().GetThreadAsync(thread);
        theirs!.Resolve(api.AliceId, DateTime.UtcNow);
        await resolving.ServiceProvider.GetRequiredService<ICommentRepository>().SaveChangesAsync();

        var now = DateTime.UtcNow;
        mine!.AddComment(api.AliceId, "Reply", now);
        var repository = replying.ServiceProvider.GetRequiredService<ICommentRepository>();
        await FluentActions.Invoking(() => repository.SaveChangesAsync()).Should().ThrowAsync<ConflictException>();
        mine.RecordReply(now);
        await repository.SaveChangesAsync();

        (await database.TextAsync($"SELECT status FROM comment_threads WHERE id = '{thread}'")).Should().Be("Open");
        (await database.ScalarAsync($"SELECT count(*) FROM comments WHERE thread_id = '{thread}'")).Should().Be(2);
    }

    [PostgresFact]
    public async Task StoredThreads_AreReadFromTheProjection_AndADetachedThreadIsStored()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var thread = await api.ThreadAsync("Anchored", anchored: true);
        var other = Guid.NewGuid();
        await database.ExecuteAsync(ProjectionSql(api.Document, DateTime.UtcNow.AddMinutes(1),
            $$"""{"v":1,"threads":[{"threadId":"{{other}}","blocks":["b1"],"quote":"x"},{"threadId":"nope","blocks":[]},7]}"""));

        await using (var scope = api.Factory.Services.CreateAsyncScope())
        {
            var stored = await scope.ServiceProvider.GetRequiredService<ICommentRepository>().GetStoredThreadsAsync(api.Document);
            stored!.Threads.Should().ContainSingle().Which.Should().BeEquivalentTo(new ProjectionThread(other, ["b1"], "x"));
            (await scope.ServiceProvider.GetRequiredService<ICommentRepository>().GetStoredThreadsAsync(Guid.NewGuid())).Should().BeNull();
        }
        var listed = await api.Alice.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/documents/{api.Document}/comments");

        listed.GetProperty("items").EnumerateArray().Single().GetProperty("anchor").GetProperty("state").GetString().Should().Be("Detached");
        (await database.TextAsync($"SELECT anchor_state FROM comment_threads WHERE id = '{thread}'")).Should().Be("Detached");
    }

    [PostgresFact]
    public async Task TheMentionSweep_ReadsProjectionsInOrder_ClaimsEachMentionOnce_AndKeepsItsCursor()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var bob = Guid.NewGuid();
        await using var scope = api.Factory.Services.CreateAsyncScope();
        var mentions = scope.ServiceProvider.GetRequiredService<IDocumentMentionRepository>();
        var at = DateTime.UtcNow.AddMinutes(-5);
        await database.ExecuteAsync(ProjectionSql(api.Document, at,
            $$"""{"v":1,"mentions":[{"id":"{{bob}}","block":"b1"},{"id":"{{bob}}","block":"b2"},{"id":"bad"},{"block":"b3"}]}"""));

        var start = new ProjectionCursor(DateTime.UnixEpoch, Guid.Empty);
        var found = await mentions.ListUpdatedAsync(start, TimeSpan.FromSeconds(10), 10);
        found.Should().ContainSingle().Which.UserIds.Should().Equal(bob);
        (await mentions.ListUpdatedAsync(new ProjectionCursor(found[0].UpdatedAt, found[0].DocumentId), TimeSpan.FromSeconds(10), 10)).Should().BeEmpty();
        (await mentions.ListUpdatedAsync(start, TimeSpan.FromHours(1), 10)).Should().BeEmpty("a projection stored within the settle time waits");
        (await mentions.NewestAsync())!.DocumentId.Should().Be(api.Document);

        (await mentions.TryAddAsync(new DocumentMention(api.Document, bob, DateTime.UtcNow))).Should().BeTrue();
        (await mentions.TryAddAsync(new DocumentMention(api.Document, bob, DateTime.UtcNow))).Should().BeFalse();
        (await mentions.TryMarkNotifiedAsync(api.Document, bob, DateTime.UtcNow)).Should().BeTrue();
        (await mentions.TryMarkNotifiedAsync(api.Document, bob, DateTime.UtcNow)).Should().BeFalse("only one sweep tells them");
        (await mentions.GetAsync(api.Document, bob))!.NotifiedAt.Should().NotBeNull();

        await mentions.SetCursorAsync("test", new ProjectionCursor(at, api.Document));
        await mentions.SetCursorAsync("test", new ProjectionCursor(at.AddMinutes(1), api.Document));
        (await mentions.GetCursorAsync("test"))!.UpdatedAt.Should().BeCloseTo(at.AddMinutes(1), TimeSpan.FromMilliseconds(1));

        // The real sweep on this database: a first run starts at the newest projection.
        await scope.ServiceProvider.GetServices<Arxtic.Application.Worker.IScheduledSweep>().OfType<DocumentMentionSweep>().Single().SweepAsync(default);
        (await mentions.GetCursorAsync(DocumentMentionSweep.CursorName))!.DocumentId.Should().Be(api.Document);
    }

    [PostgresFact]
    public async Task NotificationSubjects_MatchNullsExactly_AndTheInboxSpansWorkspaces()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var thread = Guid.NewGuid();
        await using var scope = api.Factory.Services.CreateAsyncScope();
        var notifications = scope.ServiceProvider.GetRequiredService<INotificationRepository>();
        var onThread = new Notification(api.Workspace, api.AliceId, NotificationKind.CommentReply,
            NotificationSubject.Thread(api.Document, thread), "Reply", "Body", DateTime.UtcNow.AddMinutes(-1), Guid.NewGuid(), api.AliceId);
        var onDocument = new Notification(api.Workspace, api.AliceId, NotificationKind.Mention,
            NotificationSubject.Document(api.Document), "Mention", "", DateTime.UtcNow);
        await notifications.AddAsync(onThread);
        await notifications.AddAsync(onDocument);
        await notifications.SaveChangesAsync();

        (await notifications.FindUnreadAsync(api.AliceId, NotificationKind.CommentReply, NotificationSubject.Thread(api.Document, thread)))!.Id
            .Should().Be(onThread.Id);
        (await notifications.FindUnreadAsync(api.AliceId, NotificationKind.Mention, NotificationSubject.Document(api.Document)))!.Id
            .Should().Be(onDocument.Id);
        (await notifications.FindUnreadAsync(api.AliceId, NotificationKind.Mention, NotificationSubject.Thread(api.Document, thread)))
            .Should().BeNull("a comment mention and a body mention are different subjects");
        async Task<IEnumerable<Guid>> ListAsync(NotificationFilter filter, string? cursor = null) =>
            (await notifications.ListAsync(api.AliceId, filter, cursor, limit: 10)).Items.Select(n => n.Id);
        (await ListAsync(new())).Should().Equal(onDocument.Id, onThread.Id);
        (await ListAsync(new(Kinds: [NotificationKind.CommentReply, NotificationKind.CommentAdded]))).Should().Equal(onThread.Id);
        var page = await notifications.ListAsync(api.AliceId, new(), cursor: null, limit: 1);
        var newest = page.Items.Single();
        (await ListAsync(new(), page.NextCursor)).Should().Equal(onThread.Id);
        (await ListAsync(new(Until: newest.CreatedAt))).Should().Equal(onDocument.Id, onThread.Id);
        (await ListAsync(new(Until: newest.CreatedAt.AddSeconds(-1)))).Should().Equal(onThread.Id);
        (await ListAsync(new(Since: newest.CreatedAt))).Should().BeEmpty();
        var (from, to) = (newest.CreatedAt.AddHours(-1), newest.CreatedAt);
        (await notifications.ListUnreadPeopleAsync([NotificationKind.CommentReply, NotificationKind.Mention], from, to))
            .Should().Equal(new Dictionary<Guid, DateTime> { [api.AliceId] = newest.CreatedAt });
        (await notifications.ListUnreadPeopleAsync([NotificationKind.CommentReply], newest.CreatedAt, to.AddHours(1))).Should().BeEmpty();
        await notifications.MarkReadAsync(api.AliceId, [onThread.Id, Guid.NewGuid()], DateTime.UtcNow);
        (await ListAsync(new(Unread: true))).Should().Equal(onDocument.Id);
        await notifications.MarkReadAsync(api.AliceId, ids: null, DateTime.UtcNow);
        (await ListAsync(new(Unread: true))).Should().BeEmpty();
        await notifications.DeleteByThreadAsync(thread);
        (await database.ScalarAsync("SELECT count(*) FROM notifications")).Should().Be(1);
    }

    [PostgresFact]
    public async Task OneUnreadNotificationPerSubject_IsKeptByTheDatabase_AndTheSecondWriterRefreshesTheFirst()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var thread = Guid.NewGuid();
        Notification Reply(string title) => new(api.Workspace, api.AliceId, NotificationKind.CommentReply,
            NotificationSubject.Thread(api.Document, thread), title, "Body", DateTime.UtcNow);

        // Two writers that each looked first and found nothing: the second save is refused, and its new rows discarded.
        await using (var first = api.Factory.Services.CreateAsyncScope())
        await using (var second = api.Factory.Services.CreateAsyncScope())
        {
            var one = first.ServiceProvider.GetRequiredService<INotificationRepository>();
            var two = second.ServiceProvider.GetRequiredService<INotificationRepository>();
            await one.AddAsync(Reply("First"));
            await two.AddAsync(Reply("Second"));
            await two.AddAsync(new Notification(api.Workspace, api.AliceId, NotificationKind.Mention,
                NotificationSubject.Document(api.Document), "Mention", "", DateTime.UtcNow));
            await one.SaveChangesAsync();
            await FluentActions.Invoking(() => two.SaveChangesAsync()).Should().ThrowAsync<DuplicateNotificationException>();
            await two.SaveChangesAsync(); // nothing left to save
        }
        (await database.ScalarAsync("SELECT count(*) FROM notifications")).Should().Be(1);

        // The sender looks again and refreshes the first writer's notification.
        await using (var scope = api.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<NotificationSender>().SendAsync(
                [new NotificationDraft(api.Workspace, api.AliceId, NotificationKind.CommentReply, NotificationSubject.Thread(api.Document, thread),
                    "Third", "Body")], default);
        }
        (await database.ScalarAsync("SELECT count(*) FROM notifications")).Should().Be(1);
        (await database.TextAsync("SELECT title FROM notifications")).Should().Be("Third");

        // Read ones don't count: a new event after reading adds another; sections, threads and suggestions are subjects
        // of their own, null or not.
        await database.ExecuteAsync("UPDATE notifications SET read_at = now()");
        await using (var scope = api.Factory.Services.CreateAsyncScope())
        {
            var notifications = scope.ServiceProvider.GetRequiredService<INotificationRepository>();
            await notifications.AddAsync(Reply("Fourth"));
            await notifications.AddAsync(new Notification(api.Workspace, api.AliceId, NotificationKind.CommentReply,
                NotificationSubject.Thread(api.Document, Guid.NewGuid()), "Elsewhere", "Body", DateTime.UtcNow));
            await notifications.SaveChangesAsync();
        }
        (await database.ScalarAsync("SELECT count(*) FROM notifications WHERE read_at IS NULL")).Should().Be(2);
    }

    [PostgresFact]
    public async Task ADevice_ShowsWhatConcernsItsPerson_AndTheyMaySee()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database, push: true);
        var (carol, viewer) = (Person("carol", "member"), Person("victor", "viewer"));
        await AddDeviceAsync(api.Alice, "alice");
        await AddDeviceAsync(viewer, "victor");
        (await carol.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        var thread = NotificationSubject.Thread(api.Document, Guid.NewGuid());

        await using (var scope = api.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<NotificationSender>().SendAsync(
                [
                    new(api.Workspace, api.AliceId, NotificationKind.CommentReply, thread, "Carol replied", "Is $12 right?"),
                    new(api.Workspace, api.AliceId, NotificationKind.ChangesWaiting, NotificationSubject.Document(api.Document), "1 change to review", ""),
                    new(api.Workspace, await IdAsync("carol"), NotificationKind.CommentReply, thread, "Alice replied", "No device."),
                    new(api.Workspace, await IdAsync("victor"), NotificationKind.CommentReply, thread, "Alice replied", "Viewers don't see comments.")
                ],
                default);
        }

        (await database.ScalarAsync("SELECT count(*) FROM notifications")).Should().Be(4);
        (await database.ScalarAsync("SELECT count(*) FROM \"PushPosts\"")).Should().Be(1);
        var shown = JsonDocument.Parse((await database.TextAsync("SELECT \"Message\" FROM \"PushPosts\""))!).RootElement;
        (shown.GetProperty("text").GetString(), shown.GetProperty("detail").GetString()).Should().Be(("Carol replied", "Is $12 right?"));
        shown.GetProperty("url").GetString().Should().StartWith($"/w/acme/d/{api.Document}");

        HttpClient Person(string name, string role) => api.Factory.SignedIn($"user|{name}", name, TestWorkspaces.TeamEntry(role: role));

        async Task<Guid> IdAsync(string name) => Guid.Parse((await database.TextAsync($"SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|{name}'"))!);

        // What a browser makes of its own keys.
        static async Task AddDeviceAsync(HttpClient person, string name)
        {
            using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var point = browser.ExportParameters(false).Q;
            var keys = new { p256dh = Base64Url.EncodeToString([4, .. point.X!, .. point.Y!]), auth = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)) };
            var added = await person.PutAsJsonAsync("/api/push", new { endpoint = $"https://push.example.com/{name}", keys });
            added.StatusCode.Should().Be(HttpStatusCode.NoContent, await added.Content.ReadAsStringAsync());
        }
    }

    [PostgresFact]
    public async Task PeoplesSuggestions_AreFoundByTheirQueries_AndLeftByTheOrphanSweepUntilTheyHeldABlock()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var started = await api.Alice.PostAsync($"/api/workspaces/acme/documents/{api.Document}/person-suggestion", null);
        started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
        var id = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("suggestionId").GetGuid();
        (await (await api.Alice.PostAsync($"/api/workspaces/acme/documents/{api.Document}/person-suggestion", null))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("suggestionId").GetGuid().Should().Be(id);
        await database.ExecuteAsync($"UPDATE suggestions SET created_at = now() - interval '2 days' WHERE id = '{id}'");
        await database.ExecuteAsync(ProjectionSql(api.Document, DateTime.UtcNow, """{"v":1,"suggestions":[]}"""));

        await using (var scope = api.Factory.Services.CreateAsyncScope())
        {
            var suggestions = scope.ServiceProvider.GetRequiredService<ISuggestionRepository>();
            (await suggestions.ListPendingForPeopleInChangedDocumentsAsync(DateTime.UtcNow.AddMinutes(-10), 10)).Select(s => s.Id).Should().Equal(id);
            (await suggestions.ListEmptyForPeopleAsync(DateTime.UtcNow.AddDays(-1), 10)).Select(s => s.Id).Should().Equal(id);
            (await suggestions.ListOrphanedAsync(TimeSpan.FromMinutes(1), 10)).Should().BeEmpty("it never held a block");
        }

        // It held a block once (the sweep followed it), then its marks went.
        await database.ExecuteAsync($$"""
            UPDATE document_projections SET projection = '{"v":1,"blocks":[{"id":"b1","type":"paragraph","text":"x","markdown":"x","hash":"h","pendingSuggestionIds":["{{id}}"]}],"suggestions":[{"id":"{{id}}","blocks":["b1"]}]}'
            WHERE document_id = '{{api.Document}}'
            """);
        await api.SweepAsync<PersonSuggestionSweep>();
        (await database.ScalarAsync($"SELECT count(*) FROM suggestion_edits WHERE suggestion_id = '{id}'")).Should().Be(1);
        (await database.TextAsync($"SELECT summary FROM suggestions WHERE id = '{id}'")).Should().Be("Alice suggested changes to 1 block");
        await database.ExecuteAsync($"""UPDATE document_projections SET projection = '{"{"}"v":1,"suggestions":[]{"}"}', updated_at = now() WHERE document_id = '{api.Document}'""");

        await api.SweepAsync<SuggestionOrphanSweep>();

        (await database.TextAsync($"SELECT status FROM suggestions WHERE id = '{id}'")).Should().Be("Orphaned");
    }

    [PostgresFact]
    public async Task APersonsSuggestionThatNeverHeldABlock_IsDeletedAfterADay()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var started = await api.Alice.PostAsync($"/api/workspaces/acme/documents/{api.Document}/person-suggestion", null);
        var id = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("suggestionId").GetGuid();
        await database.ExecuteAsync($"UPDATE suggestions SET created_at = now() - interval '25 hours' WHERE id = '{id}'");
        await database.ExecuteAsync(ProjectionSql(api.Document, DateTime.UtcNow.AddHours(-2), """{"v":1}"""));

        await api.SweepAsync<PersonSuggestionSweep>();

        (await database.ScalarAsync($"SELECT count(*) FROM suggestions WHERE id = '{id}'")).Should().Be(0);
    }

    // ---- helpers ----

    private static string ProjectionSql(Guid document, DateTime updatedAt, string projection) => $"""
        INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
        VALUES ('{document}', 'hash', '{projection.Replace("'", "''")}', '', '', to_tsvector('simple', ''), ARRAY[]::uuid[], 0, '{updatedAt:O}')
        ON CONFLICT (document_id) DO UPDATE SET projection = EXCLUDED.projection, updated_at = EXCLUDED.updated_at
        """;

    /// <summary>The API on the database, as Alice (Owner of "Acme") with a project and a document.</summary>
    private sealed class Api : IAsyncDisposable
    {
        public required ArxticApiFactory Factory { get; init; }
        public required HttpClient Alice { get; init; }
        public required LiveCollabClient Collab { get; init; }
        public required Guid Document { get; init; }
        public required Guid Workspace { get; init; }
        public required Guid AliceId { get; init; }

        public static async Task<Api> StartAsync(TemporaryDatabase database, bool push = false)
        {
            CollabCalls.Delays = [TimeSpan.Zero, TimeSpan.Zero];
            var collab = new LiveCollabClient();
            var factory = new ArxticApiFactory(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Database"] = database.ConnectionString,
                    ["Database:Migrate"] = "startup",
                    ["App:Role"] = "api",
                    ["Features:push"] = push.ToString()
                },
                services =>
                {
                    services.AddSingleton<ICollabClient>(collab);
                },
                inMemoryUsers: false);
            var alice = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
            var project = (await (await alice.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Roadmap" })).Content
                .ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            var created = await alice.PostAsJsonAsync("/api/workspaces/acme/documents",
                new { projectId = project, title = "Brief", content = new { markdown = "# Pricing\nStarter $12" } });
            created.EnsureSuccessStatusCode();
            var document = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            var workspace = Guid.Parse((await database.TextAsync("""SELECT "Id"::text FROM "Workspaces" WHERE "Slug" = 'acme'"""))!);
            var aliceId = Guid.Parse((await database.TextAsync("""SELECT "Id"::text FROM "Users" WHERE "Sub" = 'user|alice'"""))!);
            return new Api { Factory = factory, Alice = alice, Collab = collab, Document = document, Workspace = workspace, AliceId = aliceId };
        }

        /// <summary>A thread Alice starts through the API (anchored on "Starter", or on the whole document).</summary>
        public async Task<Guid> ThreadAsync(string body, bool anchored = false)
        {
            var block = Collab.BlockWith(Document, "Starter");
            object request = anchored
                ? new { anchor = new { start = new { block, offset = 0 }, end = new { block, offset = 7 }, quote = "Starter" }, body }
                : new { body };
            var response = await Alice.PostAsJsonAsync($"/api/workspaces/acme/documents/{Document}/comments", request);
            response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        public async Task SweepAsync<TSweep>() where TSweep : Arxtic.Application.Worker.IScheduledSweep
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetServices<Arxtic.Application.Worker.IScheduledSweep>().OfType<TSweep>().Single().SweepAsync(default);
        }

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }
}
