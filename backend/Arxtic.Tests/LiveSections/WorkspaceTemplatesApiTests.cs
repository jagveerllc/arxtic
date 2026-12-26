using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// A workspace's own templates (CONTRACTS C14.1): <c>POST documents/{id}/template</c> keeps a document's accepted text
/// and live sections, with the sources they read as slots (their settings without secrets as defaults); the gallery
/// lists them after the built-in ones; a document made from one gets the text and new sections; its maker, an Owner
/// or an Admin renames or deletes it.
/// </summary>
public sealed class WorkspaceTemplatesApiTests : IAsyncLifetime
{
    private LiveSectionsApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new LiveSectionsApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task ADocumentSavedAsATemplate_KeepsItsTextAndSections_AndANewDocumentStartsFromIt()
    {
        var (doc, page, pricing, compare) = await BriefAsync();
        var elsewhere = await _h.CreateDocumentAsync("# Notes\nOther things");
        var other = (await _h.CreateSectionAsync(elsewhere, new { title = "Other" })).GetProperty("id").GetGuid();
        (await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{compare}"), new
        {
            inputs = new object[] { new { kind = "Section", sectionId = pricing }, new { kind = "Section", sectionId = other } }
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/template"),
            new { name = "  Competitor\nbrief ", description = " Pricing, then how we compare. " });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var saved = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = saved.GetProperty("id").GetGuid();
        response.Headers.Location!.ToString().Should().Be($"/api/workspaces/{_h.Acme.Slug}/templates/{id}");
        saved.GetProperty("key").GetString().Should().Be($"workspace:{id}");
        (saved.GetProperty("name").GetString(), saved.GetProperty("description").GetString())
            .Should().Be(("Competitor brief", "Pricing, then how we compare."), "the name is one line and both are trimmed");
        (saved.GetProperty("scope").GetString(), saved.GetProperty("canManage").GetBoolean()).Should().Be(("Workspace", true));
        saved.GetProperty("createdBy").GetProperty("name").GetString().Should().Be("Max");
        saved.GetProperty("leftOut").GetInt32().Should().Be(1, "the section of another document isn't kept");
        saved.GetProperty("sections").EnumerateArray().Select(s => (s.GetProperty("ref").GetGuid(), s.GetProperty("title").GetString()))
            .Should().Equal((pricing, "Pricing"), (compare, "How we compare"));
        var slot = saved.GetProperty("inputs").EnumerateArray().Should().ContainSingle().Subject;
        (slot.GetProperty("slot").GetString(), slot.GetProperty("label").GetString(), slot.GetProperty("connector").GetString())
            .Should().Be(("source1", "Pricing page", "WebPage"));
        slot.GetProperty("fields").EnumerateArray().Select(f => f.GetString()).Should().Equal("url");
        slot.GetProperty("defaults").GetProperty("url").GetString().Should().Be("https://example.com/pricing");
        slot.GetProperty("sourceId").GetGuid().Should().Be(page.Id);
        slot.GetProperty("hint").ValueKind.Should().Be(JsonValueKind.Null);
        var stored = _h.Store.WorkspaceTemplates.Templates.Single();
        (stored.WorkspaceId, stored.SourceDocumentId, stored.CreatedByUserId).Should().Be((_h.Acme.Id, doc, _h.Member.Id));
        stored.Content.Should().Contain("Starter is $12").And.Contain(pricing.ToString());

        var list = await (await _h.As(_h.Viewer).GetAsync(_h.Url("templates"))).Content.ReadFromJsonAsync<JsonElement>();
        list.GetArrayLength().Should().Be(17, "the built-in templates, then the workspace's");
        var listed = list.EnumerateArray().Last();
        (listed.GetProperty("key").GetString(), listed.GetProperty("canManage").GetBoolean()).Should().Be(($"workspace:{id}", false));
        listed.GetProperty("leftOut").ValueKind.Should().Be(JsonValueKind.Null);
        list.EnumerateArray().First().GetProperty("scope").GetString().Should().Be("BuiltIn");
        (await (await _h.As(_h.Outsider).GetAsync(_h.Url("templates", _h.Other))).Content.ReadFromJsonAsync<JsonElement>())
            .GetArrayLength().Should().Be(16, "another workspace doesn't see it");

        var created = await _h.As(_h.Owner).PostAsJsonAsync(_h.Url("documents"), new
        {
            projectId = _h.Roadmap.Id,
            title = "Globex",
            content = new { templateKey = $"workspace:{id}", inputs = new { source1 = new { config = new { url = "https://globex.example.com/pricing" } } } }
        });

        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var copy = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        _h.Documents.Documents.Single(d => d.Id == copy).TemplateKey.Should().Be($"workspace:{id}");
        var sections = _h.Store.Sections.Where(s => s.DocumentId == copy).ToList();
        sections.Select(s => s.Title).Should().Equal("Pricing", "How we compare");
        sections.Select(s => s.Id).Should().NotIntersectWith([pricing, compare], "the new document has sections of its own");
        sections[1].UpstreamSectionIds().Should().Equal(sections[0].Id);
        var made = _h.Sources.Sources.Single(s => s.Id == sections[0].SourceIds().Single());
        (made.Name, made.ConnectorType).Should().Be(("Pricing page (Globex)", ConnectorType.WebPage), "the project has a Pricing page already");
        made.ConnectionConfig.Should().Contain("https://globex.example.com/pricing");
        _h.Collab.Created[copy]!.Json!.Value.GetRawText().Should().Contain("Starter is $12").And.Contain(sections[0].Id.ToString())
            .And.NotContain(pricing.ToString());
        foreach (var section in sections)
            _h.Collab.BlockIds(copy, section.Id).Should().NotBeEmpty($"the document holds {section.Title}'s node");
        _h.Jobs.Jobs.Where(j => j.Kind == JobKind.RunSection).Select(j => j.TargetId).Should().Contain(sections.Select(s => s.Id));

        var reused = await _h.As(_h.Owner).PostAsJsonAsync(_h.Url("documents"), new
        {
            projectId = _h.Roadmap.Id,
            title = "Acme again",
            content = new { templateKey = $"workspace:{id}", inputs = new { source1 = new { sourceId = page.Id } } }
        });
        reused.StatusCode.Should().Be(HttpStatusCode.Created, await reused.Content.ReadAsStringAsync());
        var again = (await reused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        _h.Store.Sections.First(s => s.DocumentId == again).SourceIds().Should().Equal(page.Id);

        (await _h.As(_h.Outsider).PostAsJsonAsync(_h.Url("documents", _h.Other), new
        {
            projectId = _h.Elsewhere.Id,
            title = "Not theirs",
            content = new { templateKey = $"workspace:{id}", inputs = new { source1 = new { config = new { url = "https://x.example.com" } } } }
        })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "another workspace's template is no template there");
    }

    [Fact]
    public async Task ASourcesSecrets_StayOutOfTheTemplate_AndItsHintSaysSo()
    {
        var doc = await _h.CreateDocumentAsync();
        var api = new Source(_h.Roadmap.Id, ConnectorType.Api, "Status API",
            """{"url":"https://status.example.com/v1","method":"GET","headers":{"X-Key":"s3cret"},"token":"t0ken","limit":5}""");
        _h.Sources.Sources.Add(api);
        await _h.CreateSectionAsync(doc, new { title = "Status", inputs = new[] { new { kind = "Source", sourceId = api.Id } } });

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/template"), new { name = "Status page" });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var slot = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("inputs")[0];
        slot.GetProperty("fields").EnumerateArray().Select(f => f.GetString()).Should().Equal("url", "method");
        slot.GetProperty("hint").GetString().Should().Contain("Status API has a token or headers that templates don't keep");
        _h.Store.WorkspaceTemplates.Templates.Single().Sections.Should().NotContain("s3cret").And.NotContain("t0ken").And.Contain("\"limit\":5");
    }

    [Fact]
    public async Task ANotesText_IsWhatANewNotesSourceStartsWith()
    {
        var doc = await _h.CreateDocumentAsync();
        var note = new Source(_h.Roadmap.Id, ConnectorType.Manual, "Price list", "Starter is $14 from January.");
        _h.Sources.Sources.Add(note);
        await _h.CreateSectionAsync(doc, new { title = "Prices", inputs = new[] { new { kind = "Source", sourceId = note.Id } } });

        var saved = await (await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/template"), new { name = "Prices" }))
            .Content.ReadFromJsonAsync<JsonElement>();

        var slot = saved.GetProperty("inputs")[0];
        slot.GetProperty("fields").GetArrayLength().Should().Be(0, "a note's text has no field to fill in");
        slot.GetProperty("hint").GetString().Should().Contain("Price list's text as it was");
        var created = await _h.As(_h.Member).PostAsJsonAsync(_h.Url("documents"), new
        {
            projectId = _h.Roadmap.Id,
            title = "Next year",
            content = new { templateKey = saved.GetProperty("key").GetString(), inputs = new { source1 = new { connector = "Manual", config = new { } } } }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var copy = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var made = _h.Sources.Sources.Single(s => s.Id == _h.Store.Sections.Single(x => x.DocumentId == copy).SourceIds().Single());
        (made.ConnectorType, made.ConnectionConfig).Should().Be((ConnectorType.Manual, "Starter is $14 from January."));
    }

    [Fact]
    public async Task OnlyItsMaker_AnOwnerOrAnAdmin_RenamesOrDeletesATemplate()
    {
        var (doc, _, _, _) = await BriefAsync();
        var id = (await (await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/template"), new { name = "Brief" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        (await _h.As(_h.Viewer).PutAsJsonAsync(_h.Url($"templates/{id}"), new { name = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Viewer).DeleteAsync(_h.Url($"templates/{id}"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Outsider).PutAsJsonAsync(_h.Url($"templates/{id}", _h.Other), new { name = "Mine" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "it isn't a template of their workspace");
        (await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"templates/{id}"), new { name = " " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"templates/{id}"), new { name = new string('n', 101) }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var renamed = await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"templates/{id}"), new { name = "Weekly brief", description = "For Mondays" });
        renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync());
        var view = await renamed.Content.ReadFromJsonAsync<JsonElement>();
        (view.GetProperty("name").GetString(), view.GetProperty("description").GetString(), view.GetProperty("canManage").GetBoolean())
            .Should().Be(("Weekly brief", "For Mondays", true));
        view.GetProperty("createdBy").GetProperty("name").GetString().Should().Be("Max", "renaming doesn't change who made it");

        (await _h.As(_h.Member).DeleteAsync(_h.Url($"templates/{id}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _h.Store.WorkspaceTemplates.Templates.Should().BeEmpty();
        (await _h.As(_h.Member).DeleteAsync(_h.Url($"templates/{id}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SavingIsRefused_ForViewers_TrashedDocuments_BadNames_AndAFullWorkspace()
    {
        var doc = await _h.CreateDocumentAsync();

        (await _h.As(_h.Viewer).PostAsJsonAsync(_h.Url($"documents/{doc}/template"), new { name = "Brief" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Outsider).PostAsJsonAsync(_h.Url($"documents/{doc}/template"), new { name = "Brief" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/template"), new { name = "" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/template"), new { name = "Brief", description = new string('d', 501) }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        for (var i = 0; i < WorkspaceTemplate.MaxPerWorkspace; i++)
            _h.Store.WorkspaceTemplates.Templates.Add(new WorkspaceTemplate(
                _h.Acme.Id, $"T{i}", null, null, """{"type":"doc","content":[]}""", "[]", null, _h.Owner.Id, DateTime.UtcNow));
        var full = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/template"), new { name = "Brief" });
        full.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await full.Content.ReadAsStringAsync()).Should().Contain("100 templates already");
        _h.Store.WorkspaceTemplates.Templates.Clear();

        _h.Documents.Documents.Single(d => d.Id == doc).MoveToTrash(DateTime.UtcNow);
        (await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/template"), new { name = "Brief" }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        _h.Store.WorkspaceTemplates.Templates.Should().BeEmpty();
    }

    [Fact]
    public void Keys_AreTheWorkspacePrefixAndAnId()
    {
        var id = Guid.NewGuid();
        WorkspaceTemplate.KeyOf(id).Should().Be($"workspace:{id:D}");
        WorkspaceTemplate.IdFromKey($"workspace:{id:D}").Should().Be(id);
        WorkspaceTemplate.IdFromKey($"workspace:{id:N}").Should().BeNull();
        WorkspaceTemplate.IdFromKey("battlecard").Should().BeNull();
        WorkspaceTemplate.IdFromKey(null).Should().BeNull();
    }

    /// <summary>A brief: a Pricing section reading the Pricing page, and a comparison reading Pricing.</summary>
    private async Task<(Guid Doc, Source Page, Guid Pricing, Guid Compare)> BriefAsync()
    {
        var doc = await _h.CreateDocumentAsync();
        var page = _h.AddSource();
        var pricing = (await _h.CreateSectionAsync(doc, new
        {
            title = "Pricing", instruction = "Keep the plans current.", inputs = new[] { new { kind = "Source", sourceId = page.Id } }
        })).GetProperty("id").GetGuid();
        var compare = (await _h.CreateSectionAsync(doc, new
        {
            title = "How we compare", mode = "Watch", inputs = new[] { new { kind = "Section", sectionId = pricing } }
        })).GetProperty("id").GetGuid();
        return (doc, page, pricing, compare);
    }
}
