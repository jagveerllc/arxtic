using System.Text;
using System.Text.Json;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Sources.Hooks;

/// <summary>
/// CONTRACTS C35.4 for one source: which pushes and releases ask for a check. Payloads follow GitHub's "Webhook events
/// and payloads" reference (push, release, ping), cut to the fields Arxtic reads.
/// </summary>
public class GitHubEventTests
{
    private static string Push(string @ref = "refs/heads/main", string repo = "Octo-Org/Hello-World", bool deleted = false,
        object[]? commits = null, string defaultBranch = "main") =>
        JsonSerializer.Serialize(new
        {
            @ref,
            before = "6113728f27ae82c7b1a177c8d03f9e96e0adf246",
            after = "0000000000000000000000000000000000000001",
            created = false,
            deleted,
            forced = false,
            repository = new { id = 1296269, full_name = repo, name = "Hello-World", default_branch = defaultBranch },
            installation = new { id = 42 },
            commits = commits ?? [Commit(modified: ["README.md"])],
            head_commit = (object?)null
        });

    private static object Commit(string[]? added = null, string[]? modified = null, string[]? removed = null) =>
        new { id = "0000000000000000000000000000000000000001", added = added ?? [], modified = modified ?? [], removed = removed ?? [] };

    private static string Release(string action, string repo = "octo-org/hello-world") =>
        JsonSerializer.Serialize(new
        {
            action,
            release = new { id = 1, tag_name = "v1.0.0", draft = false },
            repository = new { full_name = repo, default_branch = "main" }
        });

    private static Source GitHubSource(object settings) =>
        new(Guid.NewGuid(), ConnectorType.GitHub, "Hello", JsonSerializer.Serialize(settings));

    private static bool Wants(Source source, string eventName, string payload) =>
        new GitHubHookEventFilter().Wants(source, new HookRequest(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-GitHub-Event"] = eventName },
            Encoding.UTF8.GetBytes(payload), null, DateTimeOffset.UtcNow));

    private static readonly Source Readme = GitHubSource(new { owner = "octo-org", repo = "hello-world" });

    [Fact]
    public void APushToTheDefaultBranch_OfTheRepository_IsWanted_CaseInsensitively() =>
        Wants(Readme, "push", Push()).Should().BeTrue();

    [Theory]
    [InlineData("refs/heads/feature")]
    [InlineData("refs/tags/v1.0.0")]
    [InlineData("refs/heads/")]
    public void APushToAnotherRef_IsNotWanted(string @ref) => Wants(Readme, "push", Push(@ref)).Should().BeFalse();

    [Fact]
    public void APushToAnotherRepository_IsNotWanted() => Wants(Readme, "push", Push(repo: "octo-org/other")).Should().BeFalse();

    [Fact]
    public void DeletingTheBranch_IsNotWanted() => Wants(Readme, "push", Push(deleted: true)).Should().BeFalse();

    [Fact]
    public void ASourceOnABranch_WantsPushesToThatBranch_NotTheDefault()
    {
        var develop = GitHubSource(new { owner = "octo-org", repo = "hello-world", branch = "develop" });

        Wants(develop, "push", Push("refs/heads/develop")).Should().BeTrue();
        Wants(develop, "push", Push()).Should().BeFalse();
    }

    [Fact]
    public void ABranchWithSlashes_IsMatchedWhole()
    {
        var release = GitHubSource(new { owner = "octo-org", repo = "hello-world", branch = "release/1.x" });

        Wants(release, "push", Push("refs/heads/release/1.x")).Should().BeTrue();
        Wants(release, "push", Push("refs/heads/release/1.x-rc")).Should().BeFalse();
    }

    [Fact]
    public void WithPaths_OnlyAPushTouchingThem_IsWanted()
    {
        var docs = GitHubSource(new { owner = "octo-org", repo = "hello-world", mode = "repo", paths = new[] { "docs", "/CHANGELOG.md" } });

        Wants(docs, "push", Push(commits: [Commit(modified: ["src/app.ts"])])).Should().BeFalse();
        Wants(docs, "push", Push(commits: [Commit(modified: ["docsite/index.md"])])).Should().BeFalse("paths match whole segments");
        Wants(docs, "push", Push(commits: [Commit(added: ["docs/guide.md"])])).Should().BeTrue();
        Wants(docs, "push", Push(commits: [Commit(removed: ["CHANGELOG.md"])])).Should().BeTrue();
        Wants(docs, "push", Push(commits: [Commit(modified: ["src/a.ts"]), Commit(modified: ["docs"])])).Should().BeTrue();
    }

    [Fact]
    public void WithPaths_APushWhoseCommitListMayBeCut_IsWanted()
    {
        var docs = GitHubSource(new { owner = "octo-org", repo = "hello-world", paths = new[] { "docs" } });
        var twenty = Enumerable.Range(0, GitHubEvent.MaxListedCommits).Select(_ => Commit(modified: ["src/a.ts"])).ToArray();

        Wants(docs, "push", Push(commits: [])).Should().BeTrue("an empty list says nothing about the paths");
        Wants(docs, "push", Push(commits: twenty)).Should().BeTrue("GitHub may cut a long list");
        Wants(docs, "push", Push(commits: twenty[..19])).Should().BeFalse();
    }

    [Fact]
    public void ASinglePath_FiltersLikePaths_AsTheConnectorReadsIt()
    {
        var file = GitHubSource(new { owner = "octo-org", repo = "hello-world", path = "docs/api.md" });

        Wants(file, "push", Push(commits: [Commit(modified: ["README.md"])])).Should().BeFalse();
        Wants(file, "push", Push(commits: [Commit(modified: ["docs/api.md"])])).Should().BeTrue();
    }

    [Fact]
    public void AReleasesSource_WantsReleases_NotPushes()
    {
        var releases = GitHubSource(new { owner = "octo-org", repo = "hello-world", mode = "releases" });

        Wants(releases, "push", Push()).Should().BeFalse();
        foreach (var action in new[] { "published", "released", "edited", "deleted" })
            Wants(releases, "release", Release(action)).Should().BeTrue(action);
        foreach (var action in new[] { "created", "prereleased", "unpublished" })
            Wants(releases, "release", Release(action)).Should().BeFalse(action);
        Wants(releases, "release", Release("published", "octo-org/other")).Should().BeFalse();
        Wants(Readme, "release", Release("published")).Should().BeFalse("a file source doesn't read releases");
    }

    [Theory]
    [InlineData("ping", """{"zen":"Keep it logically awesome.","hook_id":1,"repository":{"full_name":"octo-org/hello-world"}}""")]
    [InlineData("issues", """{"action":"opened","repository":{"full_name":"octo-org/hello-world"}}""")]
    [InlineData("push", "not json")]
    [InlineData("push", "[]")]
    [InlineData("push", """{"ref":"refs/heads/main","repository":"octo-org/hello-world"}""")]
    [InlineData("push", "")]
    public void AnythingElse_IsNotWanted_AndNeverThrows(string eventName, string payload) =>
        Wants(Readme, eventName, payload).Should().BeFalse();

    [Fact]
    public void AFormEncodedDelivery_IsRead() =>
        Wants(Readme, "push", "payload=" + Uri.EscapeDataString(Push())).Should().BeTrue();

    [Fact]
    public void ANonGitHubSource_WantsNothing() =>
        Wants(new Source(Guid.NewGuid(), ConnectorType.WebPage, "Page", """{"url":"https://example.org"}"""), "push", Push())
            .Should().BeFalse();

    [Fact]
    public void Parse_ReadsTheInstallation()
    {
        var parsed = GitHubEvent.Parse("push", Encoding.UTF8.GetBytes(Push()))!;

        parsed.Kind.Should().Be(GitHubEventKind.Push);
        parsed.InstallationId.Should().Be(42);
        parsed.Branch.Should().Be("main");
        parsed.TouchedPaths.Should().Equal("README.md");
    }

    [Fact]
    public void Settings_AreReadAsTheConnectorReadsThem()
    {
        var settings = GitHubSourceSettings.Parse("""{"Owner":" octo ","repo":"hello","MODE":"Releases","paths":["/a/","","a"]}""")!;

        settings.FullName.Should().Be("octo/hello");
        settings.ReadsReleases.Should().BeTrue();
        settings.Paths.Should().Equal("a");
        GitHubSourceSettings.Parse("""{"owner":"octo"}""").Should().BeNull();
        GitHubSourceSettings.Parse("[1]").Should().BeNull();
        GitHubSourceSettings.Parse("{").Should().BeNull();
    }
}
