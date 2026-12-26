using System.Net;
using System.Text.Json;
using Arxtic.Domain.Documents;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Embeds;

/// <summary>
/// The embed routes over a session (CONTRACTS C42.5, C42.6): a guest unshared mid-session, the ETag and its 304, the
/// cheap poll (no collab call while A's stored state is unchanged, a fresh render once it changes), a host that doesn't
/// embed the section, sign-in, and the shared rate limit.
/// </summary>
public sealed class EmbedRouteTests : IAsyncLifetime
{
    private EmbedHarness _e = null!;

    public Task InitializeAsync()
    {
        _e = new EmbedHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _e.DisposeAsync();

    [Fact]
    public async Task AGuestUnsharedMidSession_GetsNotAvailableAtTheNextPoll_WithNothingOfA()
    {
        var first = await _e.GetEmbedAsync(_e.GuestOnBoth, _e.Section.Id);
        var view = await EmbedHarness.ViewAsync(first);
        view.GetProperty("status").GetString().Should().Be("ok");
        var etag = first.Headers.ETag!.Tag;

        // The owner removes the guest's share on A while the guest's editor is open on B.
        _e.H.Sharing.Shares.Remove(_e.GuestShareOnSource);

        var next = await _e.GetEmbedAsync(_e.GuestOnBoth, _e.Section.Id, ifNoneMatch: etag);
        next.StatusCode.Should().Be(HttpStatusCode.OK, "their copy is no longer current: a 304 would keep showing it");
        var gone = await EmbedHarness.ViewAsync(next);
        (gone.GetProperty("status").GetString(), gone.GetProperty("reason").GetString()).Should().Be(("unavailable", "not-available"));
        gone.GetProperty("content").ValueKind.Should().Be(JsonValueKind.Null);
        EmbedHarness.Strings(gone).Should().NotContain(s => s.Contains("Starter") || s.Contains("Pricing source") || s == "Plans");
        next.Headers.ETag!.Tag.Should().Be("\"u:not-available\"");
    }

    [Fact]
    public async Task Polls_Revalidate_AndOnlyAChangeOfAsStoredStateAsksTheCollabServiceAgain()
    {
        var first = await _e.GetEmbedAsync(_e.H.Owner, _e.Section.Id);
        var etag = first.Headers.ETag!.Tag;
        first.Headers.CacheControl!.Private.Should().BeTrue();
        first.Headers.CacheControl.NoCache.Should().BeTrue();

        var again = await _e.GetEmbedAsync(_e.H.Owner, _e.Section.Id, ifNoneMatch: etag);
        again.StatusCode.Should().Be(HttpStatusCode.NotModified);
        again.Headers.ETag!.Tag.Should().Be(etag);
        (await _e.GetEmbedAsync(_e.H.Viewer, _e.Section.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _e.GetEmbedAsync(_e.GuestOnBoth, _e.Section.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        _e.RenderCalls().Should().ContainSingle("one render serves every caller while A's stored state is unchanged")
            .Which.Should().Be($"render-section {_e.Source.Id} Reader {_e.Section.Id}");

        // An accept in A: the collab service stores it at once, so the next poll sees the new content.
        _e.SourceStored("a-2", "Starter is $20 a month.");
        var changed = await _e.GetEmbedAsync(_e.H.Owner, _e.Section.Id, ifNoneMatch: etag);
        var view = await EmbedHarness.ViewAsync(changed);
        EmbedHarness.Strings(view.GetProperty("content")).Should().Contain("Starter is $20 a month.");
        changed.Headers.ETag!.Tag.Should().NotBe(etag);
        _e.RenderCalls().Should().HaveCount(2);

        // Renaming the section changes the answer (and its ETag) without a render.
        _e.Section.Rename("Plans and prices", DateTime.UtcNow);
        var renamed = await _e.GetEmbedAsync(_e.H.Owner, _e.Section.Id, ifNoneMatch: changed.Headers.ETag.Tag);
        (await EmbedHarness.ViewAsync(renamed)).GetProperty("title").GetString().Should().Be("Plans and prices");
        _e.RenderCalls().Should().HaveCount(2);
    }

    [Fact]
    public async Task ASectionTheHostDoesntEmbed_IsNotFound_ForEveryone()
    {
        var other = _e.AddSection(_e.Source, "Other plans", null);
        _e.H.Collab.SeedSection(_e.Source.Id, other.Id, "Other words.");

        foreach (var user in new[] { _e.H.Owner, _e.H.Viewer, _e.GuestOnBoth })
            (await _e.GetEmbedAsync(user, other.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound, user.Name);
        _e.RenderCalls().Should().BeEmpty("nothing is rendered for a section B doesn't show");

        // A host without a stored projection yet (a new document) embeds nothing.
        _e.H.Documents.Projections.Remove(_e.Host.Id);
        (await _e.GetEmbedAsync(_e.H.Owner, _e.Section.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SignedOut_Is401_AndAnotherWorkspacesSlugIs404()
    {
        (await _e.H.Anonymous().GetAsync(_e.EmbedUrl(_e.Section.Id, shared: false))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _e.H.Anonymous().GetAsync(_e.EmbedUrl(_e.Section.Id, shared: true))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _e.H.As(_e.H.Outsider).GetAsync($"/api/workspaces/{_e.H.Other.Slug}/documents/{_e.Host.Id}/embeds/{_e.Section.Id}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _e.H.As(_e.H.Owner).GetAsync($"/api/workspaces/{_e.H.Other.Slug}/documents/{_e.Host.Id}/embeds/{_e.Section.Id}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "the Owner isn't a member there");
    }

    [Fact]
    public async Task TheEmbedRoutes_Share120RequestsAMinutePerPerson()
    {
        var client = _e.H.As(_e.H.Member);
        for (var i = 0; i < 60; i++)
            (await client.GetAsync(_e.EmbedUrl(_e.Section.Id, shared: false))).StatusCode.Should().Be(HttpStatusCode.OK);
        for (var i = 0; i < 60; i++)
            (await client.GetAsync(_e.H.Url("sections?q=plan"))).StatusCode.Should().Be(HttpStatusCode.OK);

        var limited = await client.GetAsync(_e.EmbedUrl(_e.Section.Id, shared: true));
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the picker and both embed routes count together");
        (await limited.Content.ReadAsStringAsync()).Should().Contain("rate-limited");
        (await _e.H.As(_e.H.Owner).GetAsync(_e.EmbedUrl(_e.Section.Id, shared: false))).StatusCode.Should().Be(HttpStatusCode.OK, "per person");
    }

    [Fact]
    public async Task AnUnavailableAnswer_IsTheSameForAGuestWhateverHappenedToA()
    {
        // B-only guest: the section is fine, in the trash, or removed: one answer, so a guest learns nothing about A.
        var answers = new List<string>();
        answers.Add(await BodyAsync());
        _e.Source.MoveToTrash(DateTime.UtcNow);
        answers.Add(await BodyAsync());
        _e.Source.RestoreFromTrash(DateTime.UtcNow);
        _e.Section.Detach(DateTime.UtcNow);
        answers.Add(await BodyAsync());
        answers.Distinct().Should().ContainSingle();

        async Task<string> BodyAsync()
        {
            var response = await _e.GetEmbedAsync(_e.GuestOnHost, _e.Section.Id);
            return response.Headers.ETag!.Tag + await response.Content.ReadAsStringAsync();
        }
    }
}
