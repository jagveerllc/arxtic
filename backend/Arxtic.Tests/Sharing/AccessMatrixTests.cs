using System.Net;
using System.Net.Http.Json;
using System.Text;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using FluentAssertions;
using Jagveer.Platform.Runtime.SignIn;
using Xunit;

namespace Arxtic.Tests.Sharing;

/// <summary>
/// Every document, sharing, public and file route that checks access through <c>IDocumentAccessResolver</c>, probed for
/// every kind of caller
/// (CONTRACTS C16.1, C16.3), on a document in the workspace, the same document restricted (C16.9) or in the trash, and a
/// document of another workspace: Owner, Admin, Member, a Viewer, a Viewer a share raised to Comment, a guest at View (by link) and at
/// Comment (by a Direct share), a signed-in person with no access, a member of another workspace, and anonymous. A
/// document the caller can't see is always 404, never 403; anonymous is 401; guests reach no workspace route. Each case
/// lists every mismatch at once, like a security reviewer's probe.
/// </summary>
public sealed class AccessMatrixTests
{
    public enum Caller { Owner, Admin, Member, Viewer, ViewerCommenter, GuestView, GuestComment, NoAccess, OtherWorkspace, Anonymous }

    public enum Target { Document, Restricted, Trashed, OtherWorkspaceDocument }

    private sealed record Probe(string Name, HttpMethod Method, Func<Ctx, string> Url, Func<Ctx, object?>? Body, Func<Caller, Target, HttpStatusCode> Expect);

    private sealed record Ctx(SharingHarness H, Document Document, DocumentShare ProbeShare, Guid VersionId, Guid FileId);

    private static bool IsEditor(Caller c) => c is Caller.Owner or Caller.Admin or Caller.Member;
    private static bool IsPublisher(Caller c) => c is Caller.Owner or Caller.Admin;
    private static bool IsMember(Caller c) => IsEditor(c) || c is Caller.Viewer or Caller.ViewerCommenter;
    private static bool IsGuest(Caller c) => c is Caller.GuestView or Caller.GuestComment;

    /// <summary>Members and Viewers reach a restricted document only through a share.</summary>
    private static bool IsShutOut(Caller c, Target t) => t == Target.Restricted && c is Caller.Member or Caller.Viewer;

    /// <summary>A workspace route of acme: only acme's members get past the filter; the role and the trash decide the rest.</summary>
    private static Func<Caller, Target, HttpStatusCode> Workspace(HttpStatusCode editor, HttpStatusCode viewer, HttpStatusCode? editorInTrash = null) =>
        (caller, target) =>
            caller == Caller.Anonymous ? HttpStatusCode.Unauthorized
            : !IsMember(caller) || target == Target.OtherWorkspaceDocument || IsShutOut(caller, target) ? HttpStatusCode.NotFound
            : IsEditor(caller) ? target == Target.Trashed ? editorInTrash ?? editor : editor
            : viewer;

    /// <summary>Publishing: Owners and Admins; other members 403.</summary>
    private static Func<Caller, Target, HttpStatusCode> Publish(HttpStatusCode ok, HttpStatusCode? inTrash = null) =>
        (caller, target) =>
            caller == Caller.Anonymous ? HttpStatusCode.Unauthorized
            : !IsMember(caller) || target == Target.OtherWorkspaceDocument || IsShutOut(caller, target) ? HttpStatusCode.NotFound
            : !IsPublisher(caller) ? HttpStatusCode.Forbidden
            : target == Target.Trashed ? inTrash ?? ok
            : ok;

    /// <summary>A <c>/api/shared/documents/{id}</c> route: anyone with View, members and guests alike.</summary>
    private static Func<Caller, Target, HttpStatusCode> Shared(HttpStatusCode ok = HttpStatusCode.OK) =>
        (caller, target) =>
            caller == Caller.Anonymous ? HttpStatusCode.Unauthorized
            : target == Target.OtherWorkspaceDocument ? caller == Caller.OtherWorkspace ? ok : HttpStatusCode.NotFound
            : IsMember(caller) ? IsShutOut(caller, target) ? HttpStatusCode.NotFound : ok
            : IsGuest(caller) && target != Target.Trashed ? ok
            : HttpStatusCode.NotFound;

    private static readonly Probe[] Probes =
    [
        // Reads first, then changes, then leaving: each case runs on fresh state.
        new("GET documents/{id}", HttpMethod.Get, c => c.H.Url($"documents/{c.Document.Id}"), null, Workspace(HttpStatusCode.OK, HttpStatusCode.OK)),
        new("POST documents/{id}/collab-token", HttpMethod.Post, c => c.H.Url($"documents/{c.Document.Id}/collab-token"), null,
            Workspace(HttpStatusCode.OK, HttpStatusCode.OK)),
        new("GET documents/{id}/sharing", HttpMethod.Get, c => c.H.Url($"documents/{c.Document.Id}/sharing"), null,
            Workspace(HttpStatusCode.OK, HttpStatusCode.OK)),
        new("POST documents/{id}/share-candidates", HttpMethod.Post, c => c.H.Url($"documents/{c.Document.Id}/share-candidates"), _ => new { q = "vic" },
            Workspace(HttpStatusCode.OK, HttpStatusCode.Forbidden)),
        new("GET documents/{id}/versions", HttpMethod.Get, c => c.H.Url($"documents/{c.Document.Id}/versions"), null,
            Workspace(HttpStatusCode.OK, HttpStatusCode.OK)),
        new("GET documents/{id}/versions/{vid}", HttpMethod.Get, c => c.H.Url($"documents/{c.Document.Id}/versions/{c.VersionId}"), null,
            Workspace(HttpStatusCode.OK, HttpStatusCode.OK)),
        new("GET documents/{id}/suggestions", HttpMethod.Get, c => c.H.Url($"documents/{c.Document.Id}/suggestions"), null,
            Workspace(HttpStatusCode.OK, HttpStatusCode.OK)),
        new("GET documents/{id}/sections", HttpMethod.Get, c => c.H.Url($"documents/{c.Document.Id}/sections"), null,
            Workspace(HttpStatusCode.OK, HttpStatusCode.OK)),
        new("GET documents/{id}/export", HttpMethod.Get, c => c.H.Url($"documents/{c.Document.Id}/export"), null,
            Workspace(HttpStatusCode.OK, HttpStatusCode.OK)),
        new("GET /api/shared", HttpMethod.Get, _ => "/api/shared", null,
            (caller, _) => caller == Caller.Anonymous ? HttpStatusCode.Unauthorized : HttpStatusCode.OK),
        new("GET /api/shared/documents/{id}", HttpMethod.Get, c => $"/api/shared/documents/{c.Document.Id}", null, Shared()),
        new("POST /api/shared/documents/{id}/collab-token", HttpMethod.Post, c => $"/api/shared/documents/{c.Document.Id}/collab-token", null, Shared()),
        new("GET /api/shared/documents/{id}/sections", HttpMethod.Get, c => $"/api/shared/documents/{c.Document.Id}/sections", null, Shared()),
        new("GET /api/shared/documents/{id}/suggestions", HttpMethod.Get, c => $"/api/shared/documents/{c.Document.Id}/suggestions", null, Shared()),
        new("GET /api/shared/documents/{id}/export", HttpMethod.Get, c => $"/api/shared/documents/{c.Document.Id}/export", null, Shared()),
        new("POST /api/links/{unknown}/redeem", HttpMethod.Post, _ => $"/api/links/{SecretTokens.Create("")}/redeem", null,
            (caller, _) => caller == Caller.Anonymous ? HttpStatusCode.Unauthorized : HttpStatusCode.NotFound),

        new("POST documents/{id}/shares", HttpMethod.Post, c => c.H.Url($"documents/{c.Document.Id}/shares"),
            c => new { userId = c.H.Tess.Id, access = "View" }, Workspace(HttpStatusCode.Created, HttpStatusCode.Forbidden, HttpStatusCode.Conflict)),
        new("PUT document-shares/{sid}", HttpMethod.Put, c => c.H.Url($"document-shares/{c.ProbeShare.Id}"), _ => new { access = "Comment" },
            Workspace(HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.Conflict)),
        new("PUT documents/{id}/link", HttpMethod.Put, c => c.H.Url($"documents/{c.Document.Id}/link"), _ => new { access = "Comment" },
            Workspace(HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.Conflict)),
        new("DELETE documents/{id}/link", HttpMethod.Delete, c => c.H.Url($"documents/{c.Document.Id}/link"), null,
            Workspace(HttpStatusCode.NoContent, HttpStatusCode.Forbidden)),
        new("PUT documents/{id}/restricted", HttpMethod.Put, c => c.H.Url($"documents/{c.Document.Id}/restricted"),
            c => new { restricted = c.Document.Restricted }, Workspace(HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.Conflict)),
        new("DELETE document-shares/{sid}", HttpMethod.Delete, c => c.H.Url($"document-shares/{c.ProbeShare.Id}"), null,
            Workspace(HttpStatusCode.NoContent, HttpStatusCode.Forbidden)),
        new("PUT documents/{id}/public-page", HttpMethod.Put, c => c.H.Url($"documents/{c.Document.Id}/public-page"), _ => new { showCitations = true },
            Publish(HttpStatusCode.OK, HttpStatusCode.Conflict)),
        new("DELETE documents/{id}/public-page", HttpMethod.Delete, c => c.H.Url($"documents/{c.Document.Id}/public-page"), null,
            Publish(HttpStatusCode.NoContent)),
        new("POST files/sign", HttpMethod.Post, c => c.H.Url("files/sign"), c => new { fileIds = new[] { c.FileId } },
            (caller, _) => caller == Caller.Anonymous ? HttpStatusCode.Unauthorized : IsMember(caller) ? HttpStatusCode.OK : HttpStatusCode.NotFound),
        new("GET /api/shared/documents/{id}/files/{fid}", HttpMethod.Get, c => $"/api/shared/documents/{c.Document.Id}/files/{c.FileId}", null, Shared()),
        new("POST /api/shared/documents/{id}/files/sign", HttpMethod.Post, c => $"/api/shared/documents/{c.Document.Id}/files/sign",
            c => new { fileIds = new[] { c.FileId } }, Shared()),
        new("GET /api/public/{unknown}", HttpMethod.Get, _ => $"/api/public/{SecretTokens.Create("")}", null, (_, _) => HttpStatusCode.NotFound),
        new("GET /api/files/{fid} badly signed", HttpMethod.Get, c => $"/api/files/{c.FileId}?exp={DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()}&sig=AAAA",
            null, (_, _) => HttpStatusCode.NotFound),
        new("DELETE /api/shared/documents/{id}", HttpMethod.Delete, c => $"/api/shared/documents/{c.Document.Id}", null,
            (caller, target) => caller == Caller.Anonymous ? HttpStatusCode.Unauthorized
                : target != Target.OtherWorkspaceDocument && caller is Caller.ViewerCommenter or Caller.GuestView or Caller.GuestComment
                    ? HttpStatusCode.NoContent
                    : HttpStatusCode.NotFound)
    ];

    public static IEnumerable<object[]> Cases() =>
        from caller in Enum.GetValues<Caller>()
        from target in Enum.GetValues<Target>()
        select new object[] { caller, target };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EveryRoute_AnswersAsC16Says(Caller caller, Target target)
    {
        await using var h = new SharingHarness();
        var link = h.Link(h.Doc, ShareAccess.View);
        h.Redeemed(link, h.Gus);
        h.Share(h.Doc, h.Gwen, ShareAccess.Comment);
        h.Share(h.Doc, h.Viewer2, ShareAccess.Comment);
        h.AddSuggestions(h.Doc);
        var document = target == Target.OtherWorkspaceDocument ? h.Foreign : h.Doc;
        var probeShare = h.Share(document, h.Uma, ShareAccess.View);
        var version = h.Versions.Add(document.Id, DocumentVersionReason.Auto);
        var file = h.AddFile(target == Target.OtherWorkspaceDocument ? h.Other : h.Acme, document);
        if (target == Target.Trashed)
            h.Doc.MoveToTrash(DateTime.UtcNow);
        h.Doc.SetRestricted(target == Target.Restricted);

        var client = ClientFor(h, caller);
        var ctx = new Ctx(h, document, probeShare, version.Id, file.Id);
        var mismatches = new StringBuilder();
        foreach (var probe in Probes)
        {
            using var request = new HttpRequestMessage(probe.Method, probe.Url(ctx));
            if (probe.Body?.Invoke(ctx) is { } body)
                request.Content = JsonContent.Create(body);
            using var response = await client.SendAsync(request);
            var expected = probe.Expect(caller, target);
            if (response.StatusCode != expected)
                mismatches.AppendLine($"{probe.Name}: expected {(int)expected}, got {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        mismatches.ToString().Should().BeEmpty($"{caller} on {target}");
    }

    [Theory]
    [InlineData(Caller.GuestView)]
    [InlineData(Caller.GuestComment)]
    [InlineData(Caller.NoAccess)]
    public async Task Guests_ReachNoWorkspaceRoute(Caller caller)
    {
        await using var h = new SharingHarness();
        h.Redeemed(h.Link(h.Doc, ShareAccess.Comment), h.Gus);
        h.Share(h.Doc, h.Gwen, ShareAccess.Comment);
        var client = ClientFor(h, caller);

        foreach (var path in new[]
                 {
                     "", "/projects", $"/projects/{h.Roadmap.Id}", "/documents", $"/documents/{h.Doc.Id}", $"/documents/{h.Doc.Id}/sharing",
                     $"/documents/{h.Doc.Id}/versions", $"/documents/{h.Doc.Id}/suggestions", "/search?q=starter", "/needs-review"
                 })
            (await client.GetAsync($"/api/workspaces/{h.Acme.Slug}{path}")).StatusCode.Should().Be(HttpStatusCode.NotFound, path);

        var mine = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/workspaces");
        mine.EnumerateArray().Select(w => w.GetProperty("slug").GetString()).Should().NotContain(h.Acme.Slug);
    }

    private static HttpClient ClientFor(SharingHarness h, Caller caller) => caller switch
    {
        Caller.Owner => h.As(h.Owner),
        Caller.Admin => h.As(h.Admin),
        Caller.Member => h.As(h.Member),
        Caller.Viewer => h.As(h.Viewer),
        Caller.ViewerCommenter => h.As(h.Viewer2),
        Caller.GuestView => h.As(h.Gus),
        Caller.GuestComment => h.As(h.Gwen),
        Caller.NoAccess => h.As(h.Tess),
        Caller.OtherWorkspace => h.As(h.Outsider),
        _ => h.Anonymous()
    };

    /// <summary>The user a signed-in caller is.</summary>
    internal static User UserFor(SharingHarness h, Caller caller) => caller switch
    {
        Caller.Owner => h.Owner,
        Caller.Admin => h.Admin,
        Caller.Member => h.Member,
        Caller.Viewer => h.Viewer,
        Caller.ViewerCommenter => h.Viewer2,
        Caller.GuestView => h.Gus,
        Caller.GuestComment => h.Gwen,
        Caller.NoAccess => h.Tess,
        Caller.OtherWorkspace => h.Outsider,
        _ => throw new ArgumentOutOfRangeException(nameof(caller))
    };
}
