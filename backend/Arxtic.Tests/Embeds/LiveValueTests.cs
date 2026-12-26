using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Embeds;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Arxtic.Tests.Sharing.SharingHarness;

namespace Arxtic.Tests.Embeds;

/// <summary>
/// Live values (CONTRACTS C42.8): who may keep one current and what they learn about it, and the worker writing what
/// sections say into the documents that show them; the SQL needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class LiveValueTests : IAsyncLifetime
{
    private EmbedHarness _e = null!;

    public Task InitializeAsync()
    {
        _e = new EmbedHarness();
        SourceSays("$49");
        HostShows("$39");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _e.DisposeAsync();

    [Fact]
    public async Task KeepingAValue_WritesWhatTheSectionSays_AndTheWorkerFollowsItsChanges()
    {
        var before = await ViewAsync(HttpMethod.Get, _e.H.Member, _e.Section.Id);
        before.GetProperty("kept").GetBoolean().Should().BeFalse();
        await EmbedAccessMatrixTests.SweepAsync(_e);
        Written().Should().BeEmpty("naming a section in the text isn't enough");

        var kept = await ViewAsync(HttpMethod.Put, _e.H.Member, _e.Section.Id);
        kept.GetProperty("kept").GetBoolean().Should().BeTrue();
        var source = kept.GetProperty("source");
        (source.GetProperty("documentTitle").GetString(), source.GetProperty("title").GetString(), source.GetProperty("value").GetString())
            .Should().Be(("Pricing source", "Plans", "$49"));
        Written().Should().Equal($"values {_e.Host.Id} {_e.Section.Id}=$49");

        HostShows("$49");
        SourceSays("$59");
        await EmbedAccessMatrixTests.SweepAsync(_e);
        Written().Should().HaveCount(2).And.EndWith($"values {_e.Host.Id} {_e.Section.Id}=$59");

        HostShows("$59");
        SourceSays(null);
        await EmbedAccessMatrixTests.SweepAsync(_e);
        Written().Should().HaveCount(2, "a section that says more than a value leaves the text as it was");
    }

    [Fact]
    public async Task OnlyMembersWhoCanChangeTheDocument_KeepValues_AndOnlyOfSectionsItMayShow()
    {
        (await SendAsync(HttpMethod.Put, _e.H.Viewer, _e.Section.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Get, _e.H.Viewer, _e.Section.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Put })
            (await SendAsync(method, _e.GuestOnBoth, _e.Section.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound, "guests aren't members");

        (await SendAsync(HttpMethod.Put, _e.H.Member, _e.ForeignSection.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ViewAsync(HttpMethod.Get, _e.H.Member, _e.ForeignSection.Id)).GetProperty("source").ValueKind.Should().Be(JsonValueKind.Null);
        (await SendAsync(HttpMethod.Put, _e.H.Member, _e.HostSection.Id)).StatusCode.Should().Be(HttpStatusCode.OK, "a document's own section");

        // A restricted document's section stays there, even for someone who can open both.
        await ViewAsync(HttpMethod.Put, _e.H.Member, _e.Section.Id);
        _e.Source.SetRestricted(true);
        (await ViewAsync(HttpMethod.Get, _e.H.Owner, _e.Section.Id)).GetProperty("source").ValueKind.Should().Be(JsonValueKind.Null);
        (await SendAsync(HttpMethod.Put, _e.H.Owner, _e.Section.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        SourceSays("$79");
        await EmbedAccessMatrixTests.SweepAsync(_e);
        Written().Should().NotContain(c => c.Contains("$79"));
    }

    [Fact]
    public async Task WhileTheCollabServiceIsDown_TheSweepKeepsItsPlace()
    {
        await ViewAsync(HttpMethod.Put, _e.H.Member, _e.Section.Id);
        SourceSays("$59");
        _e.H.Collab.Failure = new CollabUnavailableException("Down for a moment.");
        await _e.Invoking(EmbedAccessMatrixTests.SweepAsync).Should().ThrowAsync<CollabUnavailableException>();

        _e.H.Collab.Failure = null;
        await EmbedAccessMatrixTests.SweepAsync(_e);
        Written()[^1].Should().EndWith("=$59");
    }

    [Fact]
    public async Task ADocumentTheCollabServiceFailsAt_IsTriedAgain_AndDoesNotEndTheRound()
    {
        await ViewAsync(HttpMethod.Put, _e.H.Member, _e.Section.Id);
        SourceSays("$59");
        _e.H.Collab.Failure = new CollabUnavailableException("It answered 500.") { FailedAtThis = true };
        _e.H.Collab.FailuresLeft = 1;
        await EmbedAccessMatrixTests.SweepAsync(_e);
        Written().Should().HaveCount(1);

        await _e.H.Factory.Services.GetRequiredService<CollabRetries>().IdleAsync();
        Written()[^1].Should().EndWith("=$59");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADocumentBackFromTheTrash_OrOpenedUp_CatchesUpWithTheValuesItMissed(bool trash)
    {
        await ViewAsync(HttpMethod.Put, _e.H.Member, _e.Section.Id);
        HostShows("$49");
        var url = trash ? $"documents/{_e.Host.Id}" : $"documents/{_e.Source.Id}/restricted";
        await RequireAsync(trash ? await _e.H.As(_e.H.Owner).DeleteAsync(_e.H.Url(url)) : await _e.H.As(_e.H.Owner).PutAsJsonAsync(_e.H.Url(url), new { restricted = true }));
        SourceSays("$59");
        await EmbedAccessMatrixTests.SweepAsync(_e);
        Written().Should().HaveCount(1);

        // The document comes back also while the values can't be written.
        _e.H.Collab.Failure = new CollabUnavailableException("Down for a moment.");
        await BackAsync();
        _e.H.Collab.Failure = null;
        await RequireAsync(trash ? await _e.H.As(_e.H.Owner).DeleteAsync(_e.H.Url(url)) : await _e.H.As(_e.H.Owner).PutAsJsonAsync(_e.H.Url(url), new { restricted = true }));
        await BackAsync();
        Written()[^1].Should().Be($"values {_e.Host.Id} {_e.Section.Id}=$59");

        async Task BackAsync() => await RequireAsync(trash
            ? await _e.H.As(_e.H.Owner).PostAsync(_e.H.Url(url + "/restore-from-trash"), null)
            : await _e.H.As(_e.H.Owner).PutAsJsonAsync(_e.H.Url(url), new { restricted = false }));

        static async Task RequireAsync(HttpResponseMessage response) =>
            response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task OnARealDatabase_ValuesAreOffered_Kept_Counted_Updated_AndCopied()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = new FakeCollabClient();
        await using var factory = PostgresEmbedTests.Factory(database, collab);
        var owner = factory.SignedIn("user|olivia", "Olivia", TestWorkspaces.TeamEntry());
        var project = (await JsonAsync(await owner.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Pricing" }), HttpStatusCode.OK))
            .GetProperty("id").GetGuid();
        var values = await PostgresEmbedTests.DocumentAsync(owner, project, "Live values");
        var brief = await PostgresEmbedTests.DocumentAsync(owner, project, "Brief");
        var price = await SectionAsync("Pro price");
        var story = await SectionAsync("Our story");
        await StoreAsync(values, "1 minute", $$"""
            "sections":[{"sectionId":"{{price}}","block":"a","blocks":["b"],"value":"$49"},{"sectionId":"{{story}}","block":"c","blocks":["d"]}]
            """);
        await StoreAsync(brief, "1 minute", $$"""
            "values":[{"block":"p","sectionId":"{{price}}","text":"$39"},{"block":"p","sectionId":"{{story}}","text":"long ago"}]
            """);

        var offered = await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/sections?valuesFor={brief}");
        offered.EnumerateArray().Select(s => (s.GetProperty("sectionId").GetGuid(), s.GetProperty("value").GetString())).Should().Equal((price, "$49"));
        (await owner.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/sections")).GetArrayLength().Should().Be(2);

        foreach (var section in new[] { price, price, story })
            (await owner.PutAsync($"/api/workspaces/acme/documents/{brief}/values/{section}", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await database.ScalarAsync("SELECT count(*) FROM live_values")).Should().Be(2, "keeping one twice changes nothing");
        collab.Calls.Where(IsValues).Distinct().Should().Equal($"values {brief} {price}=$49");
        (await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/sections/{price}/embedded-in")).GetProperty("documents")
            .EnumerateArray().Select(d => d.GetProperty("title").GetString()).Should().Equal("Brief");

        // The worker finds a change on either side: here the section's.
        await StoreAsync(brief, "50 seconds", $$""" "values":[{"block":"p","sectionId":"{{price}}","text":"$49"}] """);
        await PostgresEmbedTests.SweepAsync(factory);
        collab.Calls.RemoveAll(IsValues);
        await StoreAsync(values, "40 seconds", $$""" "sections":[{"sectionId":"{{price}}","block":"a","blocks":["b"],"value":"$59"}] """);
        await PostgresEmbedTests.SweepAsync(factory);
        collab.Calls.Where(IsValues).Should().Equal($"values {brief} {price}=$59");

        // A copy keeps the same values current.
        var copy = (await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{brief}/duplicate", new { }), HttpStatusCode.Created))
            .GetProperty("id").GetGuid();
        (await database.ScalarAsync($"SELECT count(*) FROM live_values WHERE document_id = '{copy}'")).Should().Be(2);

        // Restricting the values' document stops them everywhere else; deleting a document takes its rows.
        collab.Calls.RemoveAll(IsValues);
        await database.ExecuteAsync($"UPDATE documents SET restricted = true WHERE id = '{values}'");
        await StoreAsync(brief, "30 seconds", $$""" "values":[{"block":"p","sectionId":"{{price}}","text":"$1"}] """);
        await PostgresEmbedTests.SweepAsync(factory);
        collab.Calls.Where(IsValues).Should().BeEmpty();
        (await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/sections?valuesFor={brief}")).GetArrayLength().Should().Be(0);
        (await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/sections?valuesFor={values}")).GetArrayLength().Should().Be(1);
        await database.ExecuteAsync($"DELETE FROM documents WHERE id = '{brief}'");
        (await database.ScalarAsync($"SELECT count(*) FROM live_values WHERE document_id = '{brief}'")).Should().Be(0);

        async Task<Guid> SectionAsync(string title) =>
            (await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{values}/sections",
                new { title, placement = new { clientInserted = true } }), HttpStatusCode.Created)).GetProperty("id").GetGuid();

        async Task StoreAsync(Guid document, string age, string projection)
        {
            await database.ExecuteAsync($"DELETE FROM document_projections WHERE document_id = '{document}'");
            await database.ExecuteAsync($$"""
                INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
                VALUES ('{{document}}', '{{age}}', '{"v":1,"stateHash":"{{age}}",{{projection}}}', '', '', to_tsvector('simple', ''), '{}', 0, now() - interval '{{age}}')
                """);
        }
    }

    private static bool IsValues(string call) => call.StartsWith("values ", StringComparison.Ordinal);

    private List<string> Written() => _e.H.Collab.Calls.Where(IsValues).ToList();

    /// <summary>The section's document was stored with the section saying this: a value, or more than one (null).</summary>
    private void SourceSays(string? value)
    {
        _e.SourceStored($"a-{value}");
        Edit(_e.Source, p => p with { Sections = p.Sections.Select(s => s.SectionId == _e.Section.Id ? s with { Value = value } : s).ToList() });
    }

    /// <summary>The host was stored with a live value of the section that says this.</summary>
    private void HostShows(string text)
    {
        _e.SetProjection(_e.Host, $"b-{text}");
        Edit(_e.Host, p => p with { Values = [new ProjectionValue("b0", _e.Section.Id, text)] });
    }

    private void Edit(Document document, Func<Projection, Projection> change)
    {
        var (projection, at) = _e.H.Documents.Projections[document.Id];
        _e.H.Documents.Projections[document.Id] = (change(projection), at);
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, User user, Guid sectionId) =>
        _e.H.As(user).SendAsync(new HttpRequestMessage(method, _e.H.Url($"documents/{_e.Host.Id}/values/{sectionId}")));

    private async Task<JsonElement> ViewAsync(HttpMethod method, User user, Guid sectionId) =>
        await EmbedHarness.ViewAsync(await SendAsync(method, user, sectionId));
}
