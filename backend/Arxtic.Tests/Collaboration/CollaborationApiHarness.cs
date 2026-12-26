using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Collaboration;
using Arxtic.Application.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.LiveSections;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Collaboration;

/// <summary>
/// The API in memory for comments, mentions, notifications and people's suggestions: <see cref="LiveSectionsApiHarness"/>
/// (Owner, Member, Viewer of Acme; Otto owns Other) plus an Admin and two people who aren't members, given View and
/// Comment on documents through Direct shares (<see cref="Grants"/>), which the access resolver reads (C16.1). Comments
/// and body mentions are in memory;
/// the stored projections' <c>threads</c> come from <see cref="LiveCollabClient"/>.
/// </summary>
public sealed class CollaborationApiHarness : IAsyncDisposable
{
    public InMemoryCommentRepository Comments { get; } = new();
    public InMemoryDocumentMentionRepository Mentions { get; } = new();
    public AccessGrants Grants { get; }
    public LiveSectionsApiHarness Live { get; }

    public User Admin { get; } = new("user|ada", "Ada", "ada@example.com");
    public User GuestViewer { get; } = new("user|gus", "Gus", "gus@example.com");
    public User GuestCommenter { get; } = new("user|gwen", "Gwen", "gwen@example.com");

    public CollaborationApiHarness(Dictionary<string, string?>? settings = null, Action<IServiceCollection>? more = null)
    {
        CollabCalls.Delays = [TimeSpan.Zero, TimeSpan.Zero];
        var documents = new InMemoryDocumentRepository();
        Grants = new AccessGrants(documents, new InMemoryDocumentSharingRepository());
        Live = new LiveSectionsApiHarness(settings, documents: documents, more: services =>
        {
            services.AddInMemoryCollaboration(Comments, Mentions, Grants);
            more?.Invoke(services);
        });
        Comments.StoredThreads = Collab.StoredThreadsOf;
        Live.Factory.Users.Users.AddRange([Admin, GuestViewer, GuestCommenter]);
        Live.Factory.Workspaces.AddMember(Live.Acme, Admin, WorkspaceRole.Admin);
    }

    public LiveCollabClient Collab => Live.Collab;
    public InMemoryNotificationRepository Notifications => Live.Notifications;
    public User Owner => Live.Owner;
    public User Member => Live.Member;
    public User Viewer => Live.Viewer;
    public User Outsider => Live.Outsider;
    public Workspace Acme => Live.Acme;
    public Workspace Other => Live.Other;

    public HttpClient As(User user) => Live.As(user);

    public HttpClient Anonymous() => Live.Factory.CreateClient();

    /// <summary>A member route under Acme (or <paramref name="workspace"/>).</summary>
    public string Url(string path, Workspace? workspace = null) => Live.Url(path, workspace);

    /// <summary>The same route under <c>/api/shared</c>.</summary>
    public static string Shared(string path) => $"/api/shared/{path}";

    /// <summary>
    /// A document in Acme ("# Pricing", "Starter is $12", "Pro is $30"), made by <paramref name="by"/>, shared with the
    /// two guests at View and Comment.
    /// </summary>
    public async Task<Guid> DocumentAsync(User? by = null, string markdown = "# Pricing\nStarter is $12\nPro is $30")
    {
        var id = await Live.CreateDocumentAsync(markdown, by ?? Owner);
        Grants.Grant(GuestViewer, id, DocumentAccessLevel.View);
        Grants.Grant(GuestCommenter, id, DocumentAccessLevel.Comment);
        return id;
    }

    /// <summary>A body for the start of a thread on "Starter" in the document's second block.</summary>
    public object AnchoredOn(Guid documentId, string body, string text = "Starter")
    {
        var block = Collab.BlockWith(documentId, text);
        var line = Collab.ProjectionOf(documentId).Blocks.Single(b => b.Id == block).Text;
        var at = line.IndexOf(text, StringComparison.Ordinal);
        return new { anchor = new { start = new { block, offset = at }, end = new { block, offset = at + text.Length }, quote = text }, body };
    }

    /// <summary>Starts a thread as <paramref name="user"/> (on a member route for members, a shared one for guests).</summary>
    public async Task<JsonElement> StartThreadAsync(User user, Guid documentId, object body)
    {
        var response = await As(user).PostAsJsonAsync(RouteFor(user, $"documents/{documentId}/comments"), body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public async Task<JsonElement> ReplyAsync(User user, Guid threadId, string body)
    {
        var response = await As(user).PostAsJsonAsync(RouteFor(user, $"comment-threads/{threadId}/replies"), new { body });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>Members use the workspace route, guests the shared one.</summary>
    public string RouteFor(User user, string path) =>
        Live.Factory.Workspaces.RoleOf(Acme, user) is null ? Shared(path) : Url(path);

    public static async Task ExpectProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().EndWith(type);
    }

    /// <summary>A mention of <paramref name="user"/> in a comment body (C2 syntax).</summary>
    public static string Mention(User user) => $"@[{user.Name}](arxtic-user:{user.Id})";

    public async Task RunSweepAsync<TSweep>() where TSweep : Arxtic.Application.Worker.IScheduledSweep
    {
        await using var scope = Live.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetServices<Arxtic.Application.Worker.IScheduledSweep>().OfType<TSweep>().Single().SweepAsync(default);
    }

    public async ValueTask DisposeAsync()
    {
        await Live.DisposeAsync();
    }
}
