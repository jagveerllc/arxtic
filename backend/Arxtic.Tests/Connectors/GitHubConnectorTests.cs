using System.Net;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.Archives;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arxtic.Tests.Connectors;

public class GitHubConnectorTests
{
    private const string Repo = "https://api.github.com/repos/acme/widgets";
    private const string Download = "https://codeload.github.com/acme/widgets/legacy.zip/1?token=once";

    /// <summary>A fake GitHub API: the branch head, files, a tree, commits and releases.</summary>
    private sealed class FakeGitHub
    {
        public string Sha { get; set; } = "1111111111111111111111111111111111111111";
        public Dictionary<string, string> Files { get; } = new()
        {
            ["README.md"] = "# Widgets\n\nVersion 1",
            ["docs/guide.md"] = "Guide text",
            ["docs/api.md"] = "API text",
            ["docsite/index.md"] = "Not under docs/",
            ["src/app.cs"] = "class App {}"
        };
        /// <summary>What the download of the repository answers, in place of a zip of <see cref="Files"/>.</summary>
        public Func<HttpResponseMessage>? Archive { get; set; }
        public string ReleasesJson { get; set; } = "[]";
        public string? ReleasesETag { get; set; }
        public FakeHttpMessageHandler Handler { get; }

        public FakeGitHub() => Handler = new FakeHttpMessageHandler(Respond);

        public IEnumerable<string> Paths => Handler.Requests.Select(r => r.RequestUri!.PathAndQuery);

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith($"{Repo}/commits/"))
                return request.Headers.Accept.Any(a => a.MediaType == "application/vnd.github.sha")
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Sha) }
                    : Http.Status(HttpStatusCode.BadRequest);
            if (url.StartsWith($"{Repo}/contents/"))
            {
                var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath["/repos/acme/widgets/contents/".Length..]);
                return Files.TryGetValue(path, out var content)
                    ? Json(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)) })
                    : Http.Status(HttpStatusCode.NotFound);
            }
            if (url.StartsWith($"{Repo}/git/trees/"))
                return Json(new { tree = Files.Select(f => new { type = "blob", path = f.Key, sha = "blob:" + f.Key, size = f.Value.Length }) });
            if (url == $"{Repo}/zipball/{Sha}")
                return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(Download) } };
            if (url == Download)
                return Archive?.Invoke() ?? Http.Bytes(ArchiveZipTests.Build(Files.Select(f => ($"acme-widgets-{Sha[..7]}/{f.Key}", f.Value)), null));
            if (url.StartsWith($"{Repo}/commits?"))
                return Json(new[] { new { sha = "abcdef0123", commit = new { message = "Fix docs\n\nbody", author = new { date = "2026-11-01T10:00:00Z", name = "Dana" } } } });
            if (url.StartsWith($"{Repo}/releases"))
            {
                if (ReleasesETag is not null && request.Headers.IfNoneMatch.Any(e => e.ToString() == ReleasesETag))
                    return Http.Status(HttpStatusCode.NotModified);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReleasesJson, Encoding.UTF8, "application/json") };
                if (ReleasesETag is not null)
                    response.Headers.ETag = System.Net.Http.Headers.EntityTagHeaderValue.Parse(ReleasesETag);
                return response;
            }
            return Http.Status(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    private static GitHubConnector Connector(FakeGitHub github) => TestGitHub.Connector(github.Handler);

    private static Source Source(string config) => new Source(Guid.NewGuid(), ConnectorType.GitHub, "Widgets", config).Sealed();

    [Fact]
    public async Task AnUnchangedHeadCommit_IsNotModified_WithoutFetchingFiles()
    {
        var github = new FakeGitHub();
        var check = new ConnectorCheck(Connector(github), ConnectorType.GitHub, """{"owner":"acme","repo":"widgets"}""");

        var first = await check.CheckAsync();
        var requestsAfterFirst = github.Handler.Requests.Count;
        var second = await check.CheckAsync();

        first.Outcome.Should().Be(SourceCheckOutcome.Changed);
        check.Latest.ETag.Should().Be(github.Sha);
        check.Latest.Text.Should().Be("# Widgets\n\nVersion 1");
        second.Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        check.Source.ReadOpenly.Should().BeTrue("no token was needed");
        github.Handler.Requests.Should().HaveCount(requestsAfterFirst + 1, "only the head commit is asked for");
        github.Paths.Last().Should().Be("/repos/acme/widgets/commits/HEAD");
    }

    [Fact]
    public async Task ANewCommit_FetchesAgain_ChangedOnlyWhenTheContentChanged()
    {
        var github = new FakeGitHub();
        var check = new ConnectorCheck(Connector(github), ConnectorType.GitHub, """{"owner":"acme","repo":"widgets","path":"README.md"}""");
        await check.CheckAsync();

        github.Sha = "2222222222222222222222222222222222222222";
        github.Files["src/app.cs"] = "class App { int x; }";
        var elsewhere = await check.CheckAsync();

        github.Sha = "3333333333333333333333333333333333333333";
        github.Files["README.md"] = "# Widgets\n\nVersion 2";
        var readme = await check.CheckAsync();

        elsewhere.Outcome.Should().Be(SourceCheckOutcome.Unchanged, "the commit touched another file");
        check.Snapshots.Snapshots.First().ETag.Should().Be("2222222222222222222222222222222222222222", "the new head is remembered");
        readme.Outcome.Should().Be(SourceCheckOutcome.Changed);
        check.Latest.DiffFromPrevious.Should().Contain("+Version 2");
    }

    [Fact]
    public async Task Paths_InFileMode_ReadsEachFile()
    {
        var github = new FakeGitHub();

        var fetch = await Connector(github).FetchAsync(
            Source("""{"owner":"acme","repo":"widgets","paths":["docs/guide.md","/README.md"]}"""), null, CancellationToken.None);

        fetch.Text.Should().Be("## docs/guide.md\nGuide text\n\n## README.md\n# Widgets\n\nVersion 1\n\n");
    }

    [Fact]
    public async Task Paths_InRepoMode_FetchOnlyFilesUnderThem()
    {
        var github = new FakeGitHub();

        var fetch = await Connector(github).FetchAsync(
            Source("""{"owner":"acme","repo":"widgets","mode":"repo","paths":["docs"]}"""), null, CancellationToken.None);

        fetch.Text.Should().Contain("## docs/api.md").And.Contain("## docs/guide.md");
        fetch.Text.Should().NotContain("docsite").And.NotContain("README").And.NotContain("app.cs");
    }

    [Fact]
    public async Task RepoMode_ReadsEveryFileWithThreeRequests()
    {
        var github = new FakeGitHub();
        for (var i = 0; i < 70; i++)
            github.Files[$"src/part{i:00}.cs"] = $"// part {i}";
        github.Files["logo.png"] = "a picture";
        github.Files["node_modules/x/index.js"] = "someone else's";
        github.Files["data.json"] = new string('1', 100_001);

        var fetch = await Connector(github).FetchAsync(Source("""{"owner":"acme","repo":"widgets","mode":"repo","token":"ghp_x"}"""), null, CancellationToken.None);

        fetch.Text.Should().StartWith("# Repository: acme/widgets\n# 75 text files\n\n## README.md\n```\n# Widgets")
            .And.Contain("// part 69").And.NotContain("a picture").And.NotContain("someone else's").And.NotContain("data.json");
        github.Handler.Requests.Should().HaveCount(3, "the head commit, the archive and where GitHub sends it from");
        github.Handler.Requests[^1].Headers.Authorization.Should().BeNull("the token is for GitHub's API only");
    }

    [Fact]
    public async Task RepoMode_SaysWhatItLeavesOut()
    {
        var github = new FakeGitHub();
        for (var i = 0; i < 85; i++)
            github.Files[$"src/part{i:00}.cs"] = $"// part {i}";

        var fetch = await Connector(github).FetchAsync(Source("""{"owner":"acme","repo":"widgets","mode":"repo"}"""), null, CancellationToken.None);

        fetch.Text.Should().Contain("# Showing 80 of 90 text files (capped)");
        fetch.Text!.Split('\n').Count(line => line.StartsWith("## ")).Should().Be(80);
    }

    [Fact]
    public async Task RepoMode_KeepsNothing_WhenTheArchiveDoesNotArrive()
    {
        var github = new FakeGitHub();
        var check = new ConnectorCheck(Connector(github), ConnectorType.GitHub, """{"owner":"acme","repo":"widgets","mode":"repo"}""");

        github.Archive = () => Http.Status(HttpStatusCode.TooManyRequests);
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Busy);
        github.Archive = () => Http.Status(HttpStatusCode.BadGateway);
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Failed);
        github.Archive = () => Http.Bytes([1, 2, 3]);
        (await check.CheckAsync()).Error.Should().StartWith("The repository can't be read whole: ").And.EndWith("Read some of its files or folders instead.");
        check.Snapshots.Snapshots.Should().NotContain(s => s.Status == SourceSnapshotStatus.Succeeded);

        github.Archive = null;
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        check.Latest.Text.Should().Contain("# 5 text files");
    }

    [Fact]
    public async Task Paths_InTreeAndCommitsModes()
    {
        var github = new FakeGitHub();

        var tree = await Connector(github).FetchAsync(
            Source("""{"owner":"acme","repo":"widgets","mode":"tree","paths":["src"]}"""), null, CancellationToken.None);
        var commits = await Connector(github).FetchAsync(
            Source("""{"owner":"acme","repo":"widgets","mode":"commits","branch":"main","paths":["docs","src"]}"""), null, CancellationToken.None);

        tree.Text.Should().Contain("- [blob] src/app.cs").And.NotContain("README");
        commits.Text.Should().Contain("Paths: docs, src").And.Contain("- **abcdef0** (2026-11-01T10:00:00Z) by Dana\n  Fix docs");
        github.Paths.Should().Contain("/repos/acme/widgets/commits?per_page=20&sha=main&path=docs")
            .And.Contain("/repos/acme/widgets/commits?per_page=20&sha=main&path=src")
            .And.Contain("/repos/acme/widgets/commits/main");
    }

    [Fact]
    public async Task Releases_AreItems_KeyedByReleaseId_WithDraftsLeftOut_AndAConditionalRequest()
    {
        var github = new FakeGitHub
        {
            ReleasesETag = "W/\"rel-1\"",
            ReleasesJson = """
                [
                  {"id": 3, "tag_name": "v3.0.0-rc.1", "name": "", "draft": false, "prerelease": true, "html_url": "https://github.com/acme/widgets/releases/tag/v3.0.0-rc.1", "body": "Release candidate", "published_at": "2026-11-01T12:00:00Z"},
                  {"id": 2, "tag_name": "v2.1.0", "name": "Widgets 2.1", "draft": false, "prerelease": false, "html_url": "https://github.com/acme/widgets/releases/tag/v2.1.0", "body": "Faster widgets", "published_at": "2026-10-01T12:00:00Z"},
                  {"id": 9, "tag_name": "v4", "name": "Secret draft", "draft": true, "prerelease": false, "body": "Not yet"}
                ]
                """
        };
        var check = new ConnectorCheck(Connector(github), ConnectorType.GitHub, """{"owner":"acme","repo":"widgets","mode":"releases","maxItems":5}""");

        var first = await check.CheckAsync();
        var second = await check.CheckAsync();

        first.Outcome.Should().Be(SourceCheckOutcome.Changed);
        first.NewItems.Select(i => i.Key).Should().Equal("release:3", "release:2");
        first.NewItems[0].Should().Be(new SourceItem("release:3", "v3.0.0-rc.1", "https://github.com/acme/widgets/releases/tag/v3.0.0-rc.1",
            new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero), "Release candidate"));
        check.Latest.Text.Should().Contain("## v3.0.0-rc.1 (pre-release)").And.Contain("## Widgets 2.1 (v2.1.0)").And.NotContain("Secret draft");
        check.Latest.ETag.Should().Be("W/\"rel-1\"");
        github.Paths.First().Should().Be("/repos/acme/widgets/releases?per_page=5");
        second.Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        github.Handler.Requests.Last().Headers.IfNoneMatch.Single().ToString().Should().Be("W/\"rel-1\"");
    }

    [Fact]
    public async Task Failed_WhenTheRepositoryIsMissing()
    {
        var github = new FakeGitHub();
        var check = new ConnectorCheck(Connector(github), ConnectorType.GitHub, """{"owner":"acme","repo":"widgets","path":"missing.md"}""");

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be("There is nothing at the source's address any more (404).");
    }

    [Theory]
    [InlineData("""{"owner":"acme","repo":"widgets","mode":"releases","paths":["docs"],"branch":"release/2.x","maxItems":100}""", null)]
    [InlineData("""{"owner":"acme"}""", "owner and a repository")]
    [InlineData("""{"owner":"../orgs","repo":"widgets"}""", "may only contain")]
    [InlineData("""{"owner":"acme","repo":"widgets","mode":"issues"}""", "Unknown GitHub mode")]
    [InlineData("""{"owner":"acme","repo":"widgets","paths":["docs/../secrets"]}""", "without '..'")]
    [InlineData("""{"owner":"acme","repo":"widgets","paths":[""]}""", "without '..'")]
    [InlineData("""{"owner":"acme","repo":"widgets","branch":"main..evil"}""", "branch name")]
    [InlineData("""{"owner":"acme","repo":"widgets","maxItems":0}""", "maxItems")]
    public void ValidateConfig(string config, string? error)
    {
        var result = Connector(new FakeGitHub()).ValidateConfig(config);

        if (error is null)
            result.Should().BeNull();
        else
            result.Should().Contain(error);
    }

    [Fact]
    public void ValidateConfig_LimitsThePaths()
    {
        var paths = string.Join(",", Enumerable.Range(0, GitHubConnector.MaxPaths + 1).Select(i => $"\"p{i}\""));

        Connector(new FakeGitHub()).ValidateConfig($$"""{"owner":"acme","repo":"widgets","paths":[{{paths}}]}""").Should().Contain("At most");
    }

    [Theory]
    [InlineData("docs/a.md", true)]
    [InlineData("docs", true)]
    [InlineData("docsite/a.md", false)]
    [InlineData("src/docs/a.md", false)]
    public void MatchesPaths_IsByWholeSegments(string path, bool matches)
    {
        GitHubConnector.MatchesPaths(path, ["docs"]).Should().Be(matches);
        GitHubConnector.MatchesPaths(path, []).Should().BeTrue();
    }

}
