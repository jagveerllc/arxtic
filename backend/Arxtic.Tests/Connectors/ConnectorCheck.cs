using Arxtic.Tests.TestSupport;
using System.Net;
using System.Text;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Arxtic.Tests.Connectors;

/// <summary>
/// Runs the real <see cref="SourceChecker"/> over one real connector and one source, with snapshots in memory, so a
/// connector's checks can be followed from Changed to Unchanged to Failed.
/// </summary>
public sealed class ConnectorCheck
{
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryWorkspaceRepository _workspaces = new();
    private readonly SourceChecker _checker;

    public ConnectorCheck(ISourceConnector connector, ConnectorType type, string? config)
    {
        var workspace = TestWorkspaces.Personal();
        _workspaces.Workspaces.Add(workspace);
        var project = new Project("Research", workspace.Id, Guid.NewGuid());
        _projects.Projects.Add(project);
        Source = new Source(project.Id, type, "Source", config, CheckInterval.Hourly).Sealed();
        _sources.Sources.Add(Source);
        _checker = new SourceChecker(_sources, Snapshots, new FakeConnectorFactory(connector), _projects, _workspaces,
            new ReadabilityLog(), Options.Create(new SourcesOptions()), Time, NullLogger<SourceChecker>.Instance);
    }

    public Source Source { get; }

    public InMemorySourceSnapshotRepository Snapshots { get; } = new();

    public ManualTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero));

    public async Task<SourceCheckResult> CheckAsync()
    {
        var result = await _checker.CheckAsync(Source.Id, SourceCheckReason.Schedule);
        Time.Advance(TimeSpan.FromHours(1));
        return result;
    }

    public SourceSnapshot Latest => Snapshots.Snapshots.Last(s => s.Status == SourceSnapshotStatus.Succeeded);
}

/// <summary>An HTTP response for fakes.</summary>
public static class Http
{
    public static HttpResponseMessage Ok(string body, string mediaType = "text/html", string? etag = null, string? lastModified = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
        if (etag is not null)
            response.Headers.ETag = System.Net.Http.Headers.EntityTagHeaderValue.Parse(etag);
        if (lastModified is not null)
            response.Content.Headers.TryAddWithoutValidation("Last-Modified", lastModified);
        return response;
    }

    public static HttpResponseMessage Bytes(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    public static HttpResponseMessage Status(HttpStatusCode status) => new(status) { Content = new StringContent("") };

    public static HttpResponseMessage Redirect(string location, HttpStatusCode status = HttpStatusCode.Found)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent("") };
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    public static string? Header(this HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
}
