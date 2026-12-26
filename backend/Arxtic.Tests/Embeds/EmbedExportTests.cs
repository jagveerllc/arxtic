using System.Net;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Embeds;

/// <summary>
/// Exports of a document with an embedded section (CONTRACTS C42.3, C42.5 "Exports apply the same rules for the
/// exporting caller"): an editor's carries the section's reader view, a guest who can't read A gets the placeholder,
/// and A's images get signed URLs (HTML) or are sent (DOCX) only when the export shows them. A document without embeds
/// exports as before.
/// </summary>
public sealed class EmbedExportTests : IAsyncLifetime
{
    private EmbedHarness _e = null!;
    private DocumentFile _image = null!;
    private DocumentFile _hiddenImage = null!;
    private DocumentFile _foreignImage = null!;

    public Task InitializeAsync()
    {
        _e = new EmbedHarness();
        _image = _e.H.AddFile(_e.H.Acme, _e.Source);
        var hidden = _e.H.AddDocument(_e.H.Acme, _e.H.Roadmap, _e.H.Owner, "Private");
        hidden.SetRestricted(true);
        _hiddenImage = _e.H.AddFile(_e.H.Acme, hidden);
        _foreignImage = _e.H.AddFile(_e.H.Other, null);
        var content = JsonDocument.Parse($$$"""
            [{"type":"paragraph","content":[{"type":"text","text":"{{{EmbedHarness.AcceptedText}}}"}]},
             {"type":"image","attrs":{"fileId":"{{{_image.Id}}}","alt":"chart"}},
             {"type":"image","attrs":{"fileId":"{{{_hiddenImage.Id}}}","alt":"private"}},
             {"type":"image","attrs":{"fileId":"{{{_foreignImage.Id}}}","alt":"elsewhere"}}]
            """).RootElement.Clone();
        _e.H.Collab.SectionRenders[(_e.Source.Id, CollabRenderView.Reader, _e.Section.Id)] = new CollabSectionRender(content, "r-image");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _e.DisposeAsync();

    private async Task<(HttpResponseMessage Response, CollabExportRequest Request)> ExportAsync(Arxtic.Domain.Users.User user, string format, bool shared)
    {
        var url = shared ? $"/api/shared/documents/{_e.Host.Id}/export?format={format}" : _e.H.Url($"documents/{_e.Host.Id}/export?format={format}");
        var before = _e.H.Collab.PostedExports.Count;
        var response = await _e.H.As(user).GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        _e.H.Collab.PostedExports.Should().HaveCount(before + 1, "a document with embeds exports through the POST");
        var request = _e.H.Collab.PostedExports[^1];
        request.DocumentId.Should().Be(_e.Host.Id);
        return (response, request.Request);
    }

    [Theory]
    [InlineData("md")]
    [InlineData("html")]
    [InlineData("docx")]
    public async Task AnEditorsExport_CarriesTheSection_AndAGuestWhoCantReadA_GetsThePlaceholder(string format)
    {
        var (_, editor) = await ExportAsync(_e.H.Member, format, shared: false);
        editor.Embeds.Should().ContainKey(_e.Section.Id);
        var content = editor.Embeds[_e.Section.Id].Content!.Value;
        EmbedHarness.Strings(content).Should().Contain(EmbedHarness.AcceptedText);

        var (_, guest) = await ExportAsync(_e.GuestOnHost, format, shared: true);
        guest.Embeds.Should().ContainSingle().Which.Value.Unavailable.Should().BeTrue();

        var (_, both) = await ExportAsync(_e.GuestOnBoth, format, shared: true);
        both.Embeds[_e.Section.Id].Unavailable.Should().BeFalse("a guest with a share on A sees its section");

        foreach (var request in new[] { editor, guest, both })
        foreach (var entry in request.Embeds.Values.Where(v => v.Content is not null))
            EmbedHarness.Strings(entry.Content!.Value).Should().NotContain(s => EmbedHarness.Canaries.Any(s.Contains));
    }

    [Fact]
    public async Task AsImagesInAnHtmlExport_GetSignedUrls_ForAGuestWhoSeesTheSection_AndNeverAnotherWorkspacesFile()
    {
        var (response, _) = await ExportAsync(_e.GuestOnBoth, "html", shared: true);
        var html = await response.Content.ReadAsStringAsync();
        html.Should().Contain(EmbedHarness.AcceptedText);
        ImageSources(html, _image.Id).Should().ContainSingle().Which.Should().StartWith($"https://arxtic.example.com/api/files/{_image.Id}?exp=",
            "A's image, though it isn't B's, because the export shows A's section");
        ImageSources(html, _foreignImage.Id).Should().BeEmpty();
        ImageSources(html, _hiddenImage.Id).Should().BeEmpty();
        html.Should().NotContain("arxtic-export.invalid");

        var (forGuest, _) = await ExportAsync(_e.GuestOnHost, "html", shared: true);
        var placeholder = await forGuest.Content.ReadAsStringAsync();
        placeholder.Should().Contain("Embedded section not available.").And.NotContain(EmbedHarness.AcceptedText).And.NotContain(_image.Id.ToString());
    }

    [Fact]
    public async Task ADocxExport_SendsAsImages_WhenItShowsTheSection()
    {
        var (_, editor) = await ExportAsync(_e.H.Member, "docx", shared: false);
        editor.Images.Should().NotBeNull();
        editor.Images!.Keys.Should().Contain(_image.Id).And.NotContain(_foreignImage.Id).And.NotContain(_hiddenImage.Id);
        editor.FileUrl.Should().BeNull();

        var (_, both) = await ExportAsync(_e.GuestOnBoth, "docx", shared: true);
        both.Images!.Keys.Should().Contain(_image.Id).And.NotContain(_hiddenImage.Id);

        var (_, guest) = await ExportAsync(_e.GuestOnHost, "docx", shared: true);
        guest.Images!.Keys.Should().NotContain(_image.Id, "the guest's export doesn't show A's section");
    }

    [Fact]
    public async Task ADocumentWithoutEmbeds_ExportsThroughTheOldRoutes()
    {
        _e.SetProjection(_e.Host, "hash-b2");
        (await _e.H.As(_e.H.Member).GetAsync(_e.H.Url($"documents/{_e.Host.Id}/export?format=md"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _e.H.As(_e.H.Member).GetAsync(_e.H.Url($"documents/{_e.Host.Id}/export?format=docx"))).StatusCode.Should().Be(HttpStatusCode.OK);
        _e.H.Collab.PostedExports.Should().BeEmpty();
        _e.H.Collab.Calls.Should().Contain($"export {_e.Host.Id} Markdown").And.Contain($"export {_e.Host.Id} Docx");
    }

    [Fact]
    public async Task AnEmbedOfAForgedOrForeignSection_ExportsAsThePlaceholder()
    {
        _e.EmbedInHost(_e.ForeignSection.Id, Guid.NewGuid(), _e.Section.Id);
        var (_, request) = await ExportAsync(_e.H.Owner, "md", shared: false);
        request.Embeds.Should().HaveCount(3);
        request.Embeds.Where(e => e.Value.Unavailable).Select(e => e.Key).Should().NotContain(_e.Section.Id).And.HaveCount(2);
        _e.RenderCalls().Should().NotContain(c => c.Contains(_e.H.Foreign.Id.ToString()), "another workspace's document is never rendered");
    }

    private static List<string> ImageSources(string html, Guid fileId) =>
        System.Text.RegularExpressions.Regex.Matches(html, "data-file-id=\"" + fileId + "\" src=\"([^\"]*)\"").Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))
            .Where(s => s.Length > 0).ToList();
}
