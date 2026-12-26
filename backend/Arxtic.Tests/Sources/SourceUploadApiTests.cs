using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Sources;

/// <summary>
/// <c>POST …/projects/{id}/sources/upload</c>: the caller's role is checked before the body is read, so a Viewer's
/// upload is never parsed (PDF parsing of up to 10 MiB is the expensive part). An upload's text stays out of responses.
/// </summary>
public sealed class SourceUploadApiTests : IAsyncLifetime
{
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly SpyParser _parser = new();
    private readonly User _member = new("user|max", "Max", "max@example.com");
    private readonly User _viewer = new("user|vera", "Vera", "vera@example.com");
    private readonly User _outsider = new("user|otto", "Otto", "otto@example.com");
    private ArxticApiFactory _factory = null!;
    private Workspace _acme = null!;
    private Project _roadmap = null!;

    public Task InitializeAsync()
    {
        _factory = new ArxticApiFactory(
            new Dictionary<string, string?>(),
            services =>
            {
                services.AddSingleton<IProjectRepository>(_projects);
                services.AddSingleton<ISourceRepository>(_sources);
                services.AddSingleton<ISourceSnapshotRepository>(new InMemorySourceSnapshotRepository());
                services.AddSingleton<IDocumentParser>(_parser);
                services.AddInMemoryLiveSections();
            });
        _factory.Users.Users.AddRange([_member, _viewer, _outsider]);
        _acme = _factory.Workspaces.AddTeam("Acme", _member.Id);
        _factory.Workspaces.AddMember(_acme, _viewer, WorkspaceRole.Viewer);
        _factory.Workspaces.AddTeam("Other", _outsider.Id);
        _roadmap = new Project("Roadmap", _acme.Id, _member.Id);
        _projects.Projects.Add(_roadmap);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task AViewersUpload_IsRefused_BeforeItsBodyIsReadOrParsed()
    {
        // Over the cap: a 413 would mean the body was read before the role check.
        var response = await Upload(_viewer, "report.pdf", new byte[IDocumentParser.MaxFileBytes + 1024]);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Upload(_viewer, "notes.txt", "hello"u8.ToArray())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Upload(_outsider, "notes.txt", "hello"u8.ToArray())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _parser.Calls.Should().Be(0);
        _sources.Sources.Should().BeEmpty();
    }

    [Fact]
    public async Task AMembersUpload_IsParsed_AndBecomesASource()
    {
        var response = await Upload(_member, "notes.txt", "Quarterly numbers"u8.ToArray());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("connectorType").GetString().Should().Be("StaticDoc");
        body.GetProperty("name").GetString().Should().Be("Notes");
        _parser.Calls.Should().Be(1);
        _sources.Sources.Should().ContainSingle().Which.ConnectionConfig.Should().Contain("Quarterly numbers");
    }

    [Fact]
    public async Task AnUploadsText_IsLeftOutOfEveryResponse_AndAnUpdateKeepsIt()
    {
        var created = await (await Upload(_member, "notes.txt", "Quarterly numbers"u8.ToArray())).Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetGuid();
        var client = OidcTestTokens.Client(_factory, OidcTestTokens.Token(_member.Sub, name: _member.Name));
        var path = $"/api/workspaces/{_acme.Slug}/projects/{_roadmap.Id}/sources";

        var responses = new[]
        {
            created,
            await client.GetFromJsonAsync<JsonElement>($"{path}/{id}"),
            (await client.GetFromJsonAsync<JsonElement>(path))[0],
            (await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{_acme.Slug}/sources"))[0].GetProperty("source")
        };
        foreach (var response in responses)
        {
            var config = response.GetProperty("connectionConfig").GetString()!;
            config.Should().Contain("\"fileName\":\"notes.txt\"").And.NotContain("Quarterly").And.NotContain("parsedContent");
        }

        // The settings dialog sends back what it was given (a rename); a client can't change the text either.
        var rename = await client.PutAsJsonAsync($"{path}/{id}", new { name = "Q3 notes", connectionConfig = created.GetProperty("connectionConfig").GetString() });
        rename.StatusCode.Should().Be(HttpStatusCode.OK);
        var other = await client.PutAsJsonAsync($"{path}/{id}", new { name = "Q3 notes", connectionConfig = """{"fileName":"x.txt","parsedContent":"Something else"}""" });
        other.StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = _sources.Sources.Should().ContainSingle().Subject;
        stored.Name.Should().Be("Q3 notes");
        stored.ConnectionConfig.Should().Contain("Quarterly numbers").And.Contain("notes.txt").And.NotContain("Something else");
    }

    [Fact]
    public async Task AnUploadOverTheCap_Is413_WithoutBeingParsed()
    {
        var response = await Upload(_member, "report.pdf", new byte[IDocumentParser.MaxFileBytes + 1]);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("file-too-large");
        _parser.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("notes.txt", "", 400, "The file is empty.")]
    [InlineData("photo.png", "x", 400, "This type of file can't be a source. Upload a PDF, CSV or TXT file.")]
    [InlineData("locked.pdf", "x", 422, "PDF isn't read: it is protected by a password.")]
    public async Task ARefusedUpload_SaysWhy(string fileName, string content, int status, string detail)
    {
        var response = await Upload(_member, fileName, System.Text.Encoding.UTF8.GetBytes(content));

        ((int)response.StatusCode).Should().Be(status);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString().Should().Be(detail);
        _sources.Sources.Should().BeEmpty();
    }

    private Task<HttpResponseMessage> Upload(User user, string fileName, byte[] content)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("application/octet-stream");
        form.Add(file, "file", fileName);
        form.Add(new StringContent("Notes"), "name");
        var client = OidcTestTokens.Client(_factory, OidcTestTokens.Token(user.Sub, name: user.Name));
        return client.PostAsync($"/api/workspaces/{_acme.Slug}/projects/{_roadmap.Id}/sources/upload", form);
    }

    /// <summary>Counts parses, reads a text file as it is, and no PDF.</summary>
    private sealed class SpyParser : IDocumentParser
    {
        public int Calls { get; private set; }

        public async Task<DocumentParseResult> ParseAsync(Stream stream, string fileName, string? contentType, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (fileName.EndsWith(".pdf"))
                throw new SourceReadException("PDF isn't read: it is protected by a password.");
            using var reader = new StreamReader(stream);
            var text = await reader.ReadToEndAsync(cancellationToken);
            return new DocumentParseResult(text, "txt", text.Length);
        }

        public bool IsSupported(string fileName) => fileName.EndsWith(".txt") || fileName.EndsWith(".pdf");
    }
}
