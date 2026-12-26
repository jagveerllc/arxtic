using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Embeds;

/// <summary>
/// Embeds on a public page (CONTRACTS C42.5 "B's public page"): a section shows, in its public view, only while its
/// own document has a live public page; otherwise only <c>{unavailable: true}</c>. The ETag takes the embeds, so an
/// accept in A refreshes B's page; the image route serves A's images only while B's page shows them. Nothing of A
/// beyond the section's title and public view, and none of the canaries, is in the page's JSON.
/// </summary>
public sealed class EmbedPublicPageTests : IAsyncLifetime
{
    private EmbedHarness _e = null!;
    private DocumentFile _image = null!;
    private string _token = null!;

    public async Task InitializeAsync()
    {
        _e = new EmbedHarness();
        _image = _e.H.AddFile(_e.H.Acme, _e.Source);
        var section = JsonDocument.Parse($$$"""
            [{"type":"paragraph","content":[{"type":"text","text":"{{{EmbedHarness.AcceptedText}}}"}]},
             {"type":"image","attrs":{"fileId":"{{{_image.Id}}}","alt":"chart"}}]
            """).RootElement.Clone();
        _e.H.Collab.SectionRenders[(_e.Source.Id, CollabRenderView.Public, _e.Section.Id)] = new CollabSectionRender(section, "p-1");
        _e.H.Collab.Renders[_e.Host.Id] = HostRender(_e.Section.Id);
        _token = await PublishAsync(_e.Host);
    }

    public async Task DisposeAsync() => await _e.DisposeAsync();

    private static CollabRender HostRender(params Guid[] embedded)
    {
        var embeds = string.Concat(embedded.Select((id, i) => $$$""",{"type":"sectionEmbed","attrs":{"id":"e{{{i}}}","sectionId":"{{{id}}}"}}"""));
        return new CollabRender(JsonDocument.Parse($$"""
            {"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"Our brief."}]}{{embeds}}]}
            """).RootElement.Clone(), "render-b");
    }

    private async Task<string> PublishAsync(Document document)
    {
        var page = await (await _e.H.As(_e.H.Owner).PutAsJsonAsync(_e.H.Url($"documents/{document.Id}/public-page"), new { showCitations = true }))
            .Content.ReadFromJsonAsync<JsonElement>();
        return page.GetProperty("url").GetString()!.Split("/p/")[1];
    }

    private async Task<(JsonElement Page, string ETag)> PageAsync()
    {
        var response = await _e.H.Anonymous().GetAsync($"/api/public/{_token}");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return (JsonDocument.Parse(body).RootElement.Clone(), response.Headers.ETag!.Tag);
    }

    private void NothingOfA(JsonElement page, bool sectionShown)
    {
        var strings = EmbedHarness.Strings(page);
        strings.Should().NotContain(s => EmbedHarness.Canaries.Any(s.Contains), "C18.5's canaries");
        strings.Should().NotContain(s => s.Contains(_e.Source.Id.ToString()) || s.Contains("Pricing source") || s.Contains(_e.H.Acme.Slug)
                                         || s.Contains("@example.com") || s.Contains("Olivia"));
        if (!sectionShown)
            strings.Should().NotContain(s => s == "Plans" || s.Contains("Starter") || s.Contains(_image.Id.ToString()));
    }

    [Fact]
    public async Task AnEmbed_ShowsOnlyWhileAHasALivePublicPage_AndTheETagFollowsIt()
    {
        var (hidden, hiddenTag) = await PageAsync();
        var entry = hidden.GetProperty("embeds").GetProperty(_e.Section.Id.ToString());
        entry.EnumerateObject().Select(p => (p.Name, p.Value.ValueKind)).Should().Equal([("unavailable", JsonValueKind.True)], "no reason, no title");
        NothingOfA(hidden, sectionShown: false);
        hiddenTag.Should().MatchRegex("^\"render-b\\.1\\.[0-9a-f]{16}\\.[0-9a-f]{64}\"$");
        _e.RenderCalls().Should().NotContain(c => c.StartsWith("render-section "), "nothing of A is rendered while A isn't public");

        var sourceToken = await PublishAsync(_e.Source);
        var (shown, shownTag) = await PageAsync();
        shownTag.Should().NotBe(hiddenTag);
        var view = shown.GetProperty("embeds").GetProperty(_e.Section.Id.ToString());
        view.GetProperty("title").GetString().Should().Be("Plans");
        view.TryGetProperty("unavailable", out _).Should().BeFalse();
        var blocks = view.GetProperty("content");
        EmbedHarness.Strings(blocks).Should().Contain(EmbedHarness.AcceptedText);
        blocks[1].GetProperty("attrs").GetProperty("fileId").GetString().Should().Be($"/api/public/{_token}/files/{_image.Id}",
            "on B's token: the page never learns A's");
        EmbedHarness.Strings(shown).Should().NotContain(s => s.Contains(sourceToken));
        NothingOfA(shown, sectionShown: true);
        _e.RenderCalls().Where(c => c.StartsWith("render-section ")).Should().OnlyContain(c => c == $"render-section {_e.Source.Id} Public {_e.Section.Id}",
            "only the section, in the public view; never A's whole document or its reader view");

        // Unchanged: a 304. An accept in A (stored at once): a new ETag, though B didn't change.
        var again = new HttpRequestMessage(HttpMethod.Get, $"/api/public/{_token}");
        again.Headers.TryAddWithoutValidation("If-None-Match", shownTag);
        (await _e.H.Anonymous().SendAsync(again)).StatusCode.Should().Be(HttpStatusCode.NotModified);
        _e.SourceStored("a-2");
        _e.H.Collab.SectionRenders[(_e.Source.Id, CollabRenderView.Public, _e.Section.Id)] = new CollabSectionRender(
            JsonDocument.Parse("""[{"type":"paragraph","content":[{"type":"text","text":"Starter is $20 a month."}]}]""").RootElement.Clone(), "p-2");
        var (accepted, acceptedTag) = await PageAsync();
        acceptedTag.Should().NotBe(shownTag);
        EmbedHarness.Strings(accepted.GetProperty("embeds")).Should().Contain("Starter is $20 a month.");

        // A unpublished: hidden again at once.
        (await _e.H.As(_e.H.Owner).DeleteAsync(_e.H.Url($"documents/{_e.Source.Id}/public-page"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var (unpublished, unpublishedTag) = await PageAsync();
        unpublished.GetProperty("embeds").GetProperty(_e.Section.Id.ToString()).GetProperty("unavailable").GetBoolean().Should().BeTrue();
        unpublishedTag.Should().Be(hiddenTag);
        NothingOfA(unpublished, sectionShown: false);
    }

    [Fact]
    public async Task AsImage_IsServedOnBsToken_OnlyWhileBsPageShowsTheSection()
    {
        var url = $"/api/public/{_token}/files/{_image.Id}";
        (await _e.H.Anonymous().GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, "A isn't public: B's page doesn't show it");

        await PublishAsync(_e.Source);
        var served = await _e.H.Anonymous().GetAsync(url);
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        served.Content.Headers.ContentType!.MediaType.Should().Be("image/png");

        _e.Section.Detach(DateTime.UtcNow);
        (await _e.H.Anonymous().GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a detached section isn't shown");
    }

    [Theory]
    [InlineData("trashed")]
    [InlineData("detached")]
    [InlineData("foreign")]
    [InlineData("own")]
    [InlineData("forged")]
    public async Task AnEmbedThatFailsStep3Or6_IsUnavailable_EvenWithAPublic(string state)
    {
        await PublishAsync(_e.Source);
        var sectionId = _e.Section.Id;
        switch (state)
        {
            case "trashed":
                _e.Source.MoveToTrash(DateTime.UtcNow);
                break;
            case "detached":
                _e.Section.Detach(DateTime.UtcNow);
                break;
            case "foreign":
                sectionId = _e.ForeignSection.Id;
                break;
            case "own":
                sectionId = _e.HostSection.Id;
                break;
            default:
                sectionId = Guid.NewGuid();
                break;
        }
        _e.H.Collab.Renders[_e.Host.Id] = HostRender(sectionId);
        _e.SetProjection(_e.Host, $"hash-{state}", sectionId);
        var (page, _) = await PageAsync();
        page.GetProperty("embeds").GetProperty(sectionId.ToString()).EnumerateObject().Select(p => p.Name).Should().Equal("unavailable");
        NothingOfA(page, sectionShown: false);
        EmbedHarness.Strings(page).Should().NotContain(s => s.Contains("Their") || s.Contains("Our own words"));
    }

    [Fact]
    public async Task APageWithoutEmbeds_HasNoEmbedsPartInItsETag_AndAnEmptyEmbedsObject()
    {
        _e.H.Collab.Renders[_e.Host.Id] = HostRender();
        var (page, etag) = await PageAsync();
        etag.Should().MatchRegex("^\"render-b\\.1\\.[0-9a-f]{16}\"$");
        page.GetProperty("embeds").EnumerateObject().Should().BeEmpty();
    }
}
