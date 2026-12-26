using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Collab;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>
/// A projection with IDs that aren't UUIDs (written before doc-core's repairDoc, or by another writer) never makes a
/// document unusable: the API's real collab client reads it, logs what it skipped, and the routes answer as usual.
/// </summary>
public sealed class ProjectionRobustnessTests : IAsyncLifetime
{
    private const string InternalSecret = "internal-secret-for-robustness-tests-0123";
    private const string TokenSecret = "token-secret-for-robustness-tests-012345";

    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly InMemoryDocumentVersionRepository _versions = new();
    private readonly CapturingLogs _logs = new();
    private readonly User _member = new("user|max", "Max", "max@example.com");
    private FakeCollabServer _server = null!;
    private ArxticApiFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _server = await FakeCollabServer.StartAsync(InternalSecret);
        using (var json = JsonDocument.Parse(ProjectionTests.BadIds))
            _server.Projection = json.RootElement.Clone();
        _factory = new ArxticApiFactory(
            new()
            {
                ["Collab:Url"] = _server.Url,
                ["Collab:InternalSecret"] = InternalSecret,
                ["Collab:TokenSecret"] = TokenSecret
            },
            services =>
            {
                services.AddSingleton<IProjectRepository>(_projects);
                services.AddSingleton<IDocumentRepository>(_documents);
                services.AddSingleton<Arxtic.Domain.Documents.IDocumentSharingRepository>(new InMemoryDocumentSharingRepository());
                services.AddSingleton<IDocumentVersionRepository>(_versions);
                services.AddSingleton<ILoggerProvider>(_logs);
                services.AddInMemoryLiveSections();
            });
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task CreatingAndRestoring_Succeed_AndTheSkippedIdsAreLogged()
    {
        _factory.Users.Users.Add(_member);
        var team = _factory.Workspaces.AddTeam("Acme", _member.Id);
        var project = new Project("Roadmap", team.Id, _member.Id);
        _projects.Projects.Add(project);
        var client = OidcTestTokens.Client(_factory, OidcTestTokens.Token(_member.Sub, name: "Max"));

        var created = await client.PostAsJsonAsync($"/api/workspaces/{team.Slug}/documents", new { projectId = project.Id, title = "Old document" });
        created.StatusCode.Should().Be(HttpStatusCode.Created, "a bad ID in the collab service's projection isn't a failure");
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var version = _versions.Add(id, DocumentVersionReason.Created);
        var restored = await client.PostAsync($"/api/workspaces/{team.Slug}/documents/{id}/versions/{version.Id}/restore", null);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/workspaces/{team.Slug}/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        _logs.Warnings.Should().Contain(m => m.Contains(id.ToString()) && m.Contains("sections[0].sectionId \"not-a-uuid\""));
    }

    private sealed class CapturingLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Warnings { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void Dispose() { }

        private sealed class Logger(CapturingLogs logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                    logs.Warnings.Enqueue(formatter(state, exception));
            }
        }
    }
}
