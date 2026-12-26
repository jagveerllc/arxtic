using System.Net;
using System.Text.Json;
using Arxtic.Application.Documents.Embeds;
using Arxtic.Application.Worker;
using Arxtic.Domain.Users;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Embeds;

/// <summary>
/// The embed routes' access matrix (CONTRACTS C42.5, C42.6): every kind of caller against every state of the embedded
/// section's document A, each answer checked whole: the status, the reason, and that an unavailable answer names
/// nothing beyond the section ID B holds (no title, content, document, time or source), parsed from the JSON. Each
/// case lists every mismatch at once.
/// </summary>
public sealed class EmbedAccessMatrixTests
{
    public enum State { Normal, SourceInTrash, SourceDeleted, SectionDetached, SectionDeleted, SectionDeletedUnseen, OtherWorkspace, SameDocument, Forged }

    public enum Caller { Owner, Member, Viewer, GuestOnHost, GuestOnBoth, NoAccess, OtherWorkspaceMember }

    private static User Person(EmbedHarness e, Caller caller) => caller switch
    {
        Caller.Owner => e.H.Owner,
        Caller.Member => e.H.Member,
        Caller.Viewer => e.H.Viewer,
        Caller.GuestOnHost => e.GuestOnHost,
        Caller.GuestOnBoth => e.GuestOnBoth,
        Caller.NoAccess => e.H.Tess,
        _ => e.H.Outsider
    };

    private static bool IsMember(Caller c) => c is Caller.Owner or Caller.Member or Caller.Viewer;

    /// <summary>C42.5's answer: null for 404 (no access to B), "ok", or the reason.</summary>
    public static string? Expected(Caller caller, State state)
    {
        if (caller is Caller.NoAccess or Caller.OtherWorkspaceMember)
            return null;
        if (IsMember(caller))
            return state switch
            {
                State.Normal => "ok",
                State.SourceInTrash => "source-in-trash",
                State.SectionDetached or State.SectionDeleted => "section-removed",
                _ => "not-available"
            };
        return caller == Caller.GuestOnBoth && state == State.Normal ? "ok" : "not-available";
    }

    private static async Task<Guid> ArrangeAsync(EmbedHarness e, State state)
    {
        switch (state)
        {
            case State.SourceInTrash:
                e.Source.MoveToTrash(DateTime.UtcNow);
                return e.Section.Id;
            case State.SourceDeleted:
                // The sweep saw the section in A first, so only A's own access decides.
                await SweepAsync(e);
                e.H.Documents.Documents.Remove(e.Source);
                e.H.Store.Sections.Remove(e.Section);
                return e.Section.Id;
            case State.SectionDetached:
                e.Section.Detach(DateTime.UtcNow);
                return e.Section.Id;
            case State.SectionDeleted:
                await SweepAsync(e);
                e.H.Store.Sections.Remove(e.Section);
                return e.Section.Id;
            case State.SectionDeletedUnseen:
                e.H.Store.Sections.Remove(e.Section);
                return e.Section.Id;
            case State.OtherWorkspace:
                e.EmbedInHost(e.ForeignSection.Id);
                return e.ForeignSection.Id;
            case State.SameDocument:
                e.EmbedInHost(e.HostSection.Id);
                return e.HostSection.Id;
            case State.Forged:
                var forged = Guid.NewGuid();
                e.EmbedInHost(forged);
                return forged;
            default:
                return e.Section.Id;
        }
    }

    internal static async Task SweepAsync(EmbedHarness e)
    {
        using var scope = e.H.Factory.Services.CreateScope();
        await scope.ServiceProvider.GetServices<IScheduledSweep>().OfType<EmbedSweep>().Single().SweepAsync(CancellationToken.None);
    }

    public static TheoryData<State> States() => new(Enum.GetValues<State>());

    [Theory]
    [MemberData(nameof(States))]
    public async Task EveryCaller_GetsExactlyC42_5sAnswer(State state)
    {
        await using var e = new EmbedHarness();
        var sectionId = await ArrangeAsync(e, state);
        var mismatches = new List<string>();

        foreach (var caller in Enum.GetValues<Caller>())
        {
            var user = Person(e, caller);
            var expected = Expected(caller, state);
            // Members use either route; guests only the shared one (a workspace route is 404 for them).
            var routes = IsMember(caller) ? new[] { false, true } : caller is Caller.GuestOnHost or Caller.GuestOnBoth ? [true] : new[] { false, true };
            foreach (var shared in routes)
            {
                var response = await e.GetEmbedAsync(user, sectionId, shared);
                var body = await response.Content.ReadAsStringAsync();
                var where = $"{caller} on {(shared ? "shared" : "workspace")} route";
                if (expected is null)
                {
                    if (response.StatusCode != HttpStatusCode.NotFound)
                        mismatches.Add($"{where}: {(int)response.StatusCode}, expected 404");
                    else if (body.Contains(e.Source.Id.ToString()) || body.Contains("Pricing source") || body.Contains("Plans"))
                        mismatches.Add($"{where}: the 404 names A");
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    mismatches.Add($"{where}: {(int)response.StatusCode} {body}");
                    continue;
                }
                var view = JsonDocument.Parse(body).RootElement;
                var etag = response.Headers.ETag?.Tag;
                Check(mismatches, where, e, view, etag, expected, sectionId, memberUrl: IsMember(caller));
            }
            if (caller is Caller.GuestOnHost or Caller.GuestOnBoth)
            {
                var workspace = await e.GetEmbedAsync(user, sectionId, shared: false);
                if (workspace.StatusCode != HttpStatusCode.NotFound)
                    mismatches.Add($"{caller} on the workspace route: {(int)workspace.StatusCode}, expected 404");
            }
        }
        mismatches.Should().BeEmpty();

        // Whatever happened, the API only ever asked the collab service for the section's reader view.
        e.RenderCalls().Should().NotContain(c => !c.StartsWith("render-section ") || !c.Contains(" Reader "));
        e.H.Collab.Calls.Should().NotContain(c => c.Contains(e.Source.Id.ToString()) && !c.StartsWith("render-section "));
    }

    private static void Check(List<string> mismatches, string where, EmbedHarness e, JsonElement view, string? etag, string expected, Guid sectionId, bool memberUrl)
    {
        void Expect(bool ok, string what)
        {
            if (!ok)
                mismatches.Add($"{where}: {what}");
        }

        Expect(view.GetProperty("sectionId").GetGuid() == sectionId, "sectionId");
        Expect(view.GetProperty("pollSeconds").GetInt32() == 30, "pollSeconds");
        var strings = EmbedHarness.Strings(view);
        Expect(!strings.Any(s => EmbedHarness.Canaries.Any(c => s.Contains(c, StringComparison.Ordinal))), "a canary leaked");
        if (expected == "ok")
        {
            Expect(view.GetProperty("status").GetString() == "ok", $"status {view.GetProperty("status")}");
            Expect(view.GetProperty("reason").ValueKind == JsonValueKind.Null, "reason");
            Expect(view.GetProperty("title").GetString() == "Plans", "title");
            var texts = EmbedHarness.Strings(view.GetProperty("content")).Where(s => s is not ("type" or "paragraph" or "text" or "content")).ToList();
            Expect(texts.SequenceEqual([EmbedHarness.AcceptedText]), $"content {string.Join("|", texts)}");
            Expect(view.GetProperty("renderHash").GetString() is { Length: > 0 } hash && etag is not null && etag.StartsWith($"\"{hash}.", StringComparison.Ordinal),
                $"etag {etag}");
            var source = view.GetProperty("source");
            Expect(source.GetProperty("documentId").GetGuid() == e.Source.Id, "source.documentId");
            Expect(source.GetProperty("title").GetString() == "Pricing source", "source.title");
            var url = memberUrl ? $"/w/{e.H.Acme.Slug}/d/{e.Source.Id}" : $"/shared/d/{e.Source.Id}";
            Expect(source.GetProperty("url").GetString() == url, $"source.url {source.GetProperty("url")}, expected {url}");
            Expect(view.GetProperty("lastChangedAt").ValueKind == JsonValueKind.Null, "lastChangedAt: never run");
            return;
        }
        Expect(view.GetProperty("status").GetString() == "unavailable", $"status {view.GetProperty("status")}");
        Expect(view.GetProperty("reason").GetString() == expected, $"reason {view.GetProperty("reason")}, expected {expected}");
        Expect(etag == $"\"u:{expected}\"", $"etag {etag}");
        foreach (var name in new[] { "title", "content", "renderHash", "lastChangedAt", "source" })
            Expect(view.GetProperty(name).ValueKind == JsonValueKind.Null, $"{name} isn't null");
        Expect(!strings.Any(s => s.Contains(e.Source.Id.ToString(), StringComparison.OrdinalIgnoreCase) || s.Contains("Pricing source") || s == "Plans"
                                 || s == e.Source.WorkspaceId.ToString() || s.Contains(e.H.Acme.Slug)), "names A, its section or its workspace");
    }
}
