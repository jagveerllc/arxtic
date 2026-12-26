using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arxtic.Application.Archives;
using Arxtic.Application.Connectors;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// Connector for GitHub repositories via the GitHub REST API.
/// Fetches repository contents (README, files at paths, the whole repository, recent commits, the tree) or
/// releases.
///
/// ConnectionConfig expected JSON:
/// {
///   "owner": "octocat",
///   "repo": "hello-world",
///   "path": "README.md",         // optional, defaults to repo root README
///   "paths": ["docs", "a.md"],   // optional: only these files and directories (instead of "path")
///   "branch": "main",            // optional, defaults to repo default branch
///   "mode": "file|repo|commits|tree|releases", // optional, defaults to "file"
///   "maxItems": 20,              // optional, releases mode: how many (at most 100)
///   "token": "ghp_..."           // optional, for private repos
/// }
///
/// The change signal is the branch's head commit SHA, asked for before anything else: when it matches the last
/// check's, nothing more is fetched. Releases mode asks for the release list conditionally (ETag) instead, and
/// reports each release as an item keyed by its id.
/// </summary>
public class GitHubConnector : ISourceConnector
{
    public const int MaxPaths = 20;
    public const int DefaultReleases = 20;
    private const int MaxReleaseBodyChars = 4000;

    private static readonly string[] Modes = ["file", "repo", "commits", "tree", "releases"];
    private static readonly Regex NamePattern = new("^[A-Za-z0-9_.-]{1,100}$", RegexOptions.Compiled);

    private readonly OutboundHttp _http;
    private readonly ICredentialAccess _credentials;
    private readonly IGitHubAppTokens _appTokens;
    private readonly GitHubOptions _options;
    private readonly ILogger<GitHubConnector> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public GitHubConnector(
        OutboundHttp http,
        ICredentialAccess credentials,
        IGitHubAppTokens appTokens,
        IOptions<GitHubOptions> options,
        ILogger<GitHubConnector> logger)
    {
        _http = http;
        _credentials = credentials;
        _appTokens = appTokens;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Fetching GitHub content for source {SourceId}", source.Id);

        if (string.IsNullOrWhiteSpace(source.ConnectionConfig))
            throw new SourceReadException($"Source {source.Id} has no connection configuration.");

        var config = ParseConfig(source.ConnectionConfig);
        if (config is null || string.IsNullOrWhiteSpace(config.Owner) || string.IsNullOrWhiteSpace(config.Repo))
            throw new SourceReadException($"Source {source.Id} has invalid GitHub connection config. Required: owner, repo.");
        if (ValidateConfig(config) is { } invalid)
            throw new SourceReadException(invalid!);

        var client = await CreateClientAsync(source, config, cancellationToken);
        var mode = config.Mode?.ToLowerInvariant() ?? "file";
        if (mode == "releases")
            return await FetchReleasesAsync(client, config, previous, cancellationToken);

        // Commit SHA first: an unchanged branch head means unchanged content, without fetching any files.
        var sha = await HeadShaAsync(client, config, cancellationToken);
        if (previous?.ETag == sha)
            return ConnectorFetch.Unmodified(sha);

        var (content, contentType) = mode switch
        {
            "repo" => (await FetchRepoAsync(client, config, sha, cancellationToken), "text/plain"),
            "commits" => (await FetchCommitsAsync(client, config, cancellationToken), "text/markdown"),
            "tree" => (await FetchTreeAsync(client, config, cancellationToken), "text/markdown"),
            _ => (await FetchFilesAsync(client, config, cancellationToken), "text/plain")
        };

        return ConnectorFetch.Content(content, contentType, etag: sha);
    }

    /// <summary>
    /// The catalog leaves out <c>token</c>, which is a secret: the GitHub form asks for it. Sources read through the
    /// project's GitHub connection when they have no token.
    /// </summary>
    public ConnectorDescriptor Describe() => new(
        // The App, when this server has it, is the only credential kind: a source's own token is a setting (C35.3).
        ConnectorType.GitHub, "GitHub", ConnectorGroup.Code, CredentialProvider: "github", CredentialNeed.Optional,
        _options.App.Configured ? [CredentialKind.GitHubApp] : [],
        [
            new ConfigField("owner", "Owner", ConfigFieldKind.Text, Required: true, Placeholder: "octocat", MaxLength: 100),
            new ConfigField("repo", "Repository", ConfigFieldKind.Text, Required: true, Placeholder: "hello-world", MaxLength: 100),
            new ConfigField("mode", "Read", ConfigFieldKind.Select, Required: false, Options: Modes,
                Help: "file (default): a file or directory; repo: every text file; commits; tree; releases, each an item."),
            new ConfigField("branch", "Branch", ConfigFieldKind.Text, Required: false, Help: "The default branch when empty.", MaxLength: 250),
            new ConfigField("path", "Path", ConfigFieldKind.Text, Required: false, Placeholder: "README.md", MaxLength: 500, ShowWhen: "mode=file"),
            new ConfigField("paths", "Only these paths", ConfigFieldKind.StringList, Required: false, MaxLength: 500, Max: MaxPaths),
            new ConfigField("maxItems", "Most releases", ConfigFieldKind.Number, Required: false, Min: 1, Max: 100, ShowWhen: "mode=releases")
        ],
        HookModes: [HookMode.GitHub], AppHook: _options.App.Configured, ListsItems: true, CheckInterval.Daily, Available: true);

    public string? ValidateConfig(string? connectionConfig)
    {
        var config = ParseConfig(connectionConfig);
        if (config is null || string.IsNullOrWhiteSpace(config.Owner) || string.IsNullOrWhiteSpace(config.Repo))
            return "A GitHub source needs an owner and a repository: {\"owner\": \"...\", \"repo\": \"...\"}.";
        return ValidateConfig(config);
    }

    /// <summary>
    /// A source that reads through the project's GitHub App connection names a repository the connection may read
    /// (C35.2); one with its own token, or in a project without the App, isn't checked here.
    /// </summary>
    public async Task ValidateAccessAsync(Guid projectId, string? connectionConfig, CancellationToken ct)
    {
        if (ParseConfig(connectionConfig) is not { Owner: { } owner, Repo: { } repo } config || !string.IsNullOrWhiteSpace(config.Token))
            return;
        ConnectorCredential credential;
        try
        {
            credential = await _credentials.GetAsync(projectId, ConnectorType.GitHub, ct);
        }
        catch (Exception ex) when (ex is CredentialMissingException or ConnectAgainException)
        {
            // Nothing to read through yet, or a connection its checks already report.
            return;
        }
        if (GitHubAppRepositories.Refusal(credential.Settings, owner, repo) is { } refusal)
            throw new CredentialRejectedException(ConnectorType.GitHub, refusal);
    }

    public string? Destination(string? connectionConfig) =>
        ParseConfig(connectionConfig) is { Owner: { } owner, Repo: { } repo } && owner.Trim().Length > 0 && repo.Trim().Length > 0
            ? $"{owner.Trim()}/{repo.Trim()}".ToLowerInvariant()
            : null;

    private static string? ValidateConfig(GitHubConfig config)
    {
        if (!NamePattern.IsMatch(config.Owner!.Trim()) || !NamePattern.IsMatch(config.Repo!.Trim())
            || config.Owner.Trim() is "." or ".." || config.Repo.Trim() is "." or "..")
            return "The GitHub owner and repository may only contain letters, digits, '-', '_' and '.'.";
        if (config.Mode is { } mode && !Modes.Contains(mode.ToLowerInvariant()))
            return $"Unknown GitHub mode '{mode}'. Use one of: {string.Join(", ", Modes)}.";
        if (config.Paths is { } paths)
        {
            if (paths.Length > MaxPaths)
                return $"At most {MaxPaths} paths.";
            if (paths.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 500 || p.Split('/').Contains("..")))
                return "Each path must be a repository path of at most 500 characters, without '..'.";
        }
        if (config.Branch is { } branch && (branch.Length > 250 || branch.Contains("..") || branch.Any(char.IsWhiteSpace)))
            return "The branch name is not valid.";
        if (config.MaxItems is < 1 or > 100)
            return "maxItems must be between 1 and 100.";
        return null;
    }

    private async Task<GitHubApi> CreateClientAsync(Source source, GitHubConfig config, CancellationToken cancellationToken)
    {
        var (token, credential) = await ResolveTokenAsync(source, config, cancellationToken);
        // An installation token GitHub refuses is minted again once before the credential counts as rejected.
        Func<string, CancellationToken, Task<string>>? renew =
            credential is not null && long.TryParse(credential.AccountId, out var installationId)
                ? (refused, ct) => _appTokens.RenewAsync(installationId, config.Owner!.Trim(), config.Repo!.Trim(),
                    GitHubAppRepositories.RepositoryId(credential.Settings, config.Owner!, config.Repo!), refused, ct)
                : null;
        return new GitHubApi(_http, _options, string.IsNullOrWhiteSpace(token) ? null : token, renew);
    }

    /// <summary>The repository's path under the API (<c>GitHub:ApiBaseUrl</c>).</summary>
    private static string RepoUrl(GitHubConfig config) =>
        $"repos/{Uri.EscapeDataString(config.Owner!.Trim())}/{Uri.EscapeDataString(config.Repo!.Trim())}";

    private static string Ref(GitHubConfig config) =>
        string.IsNullOrWhiteSpace(config.Branch) ? "HEAD" : Uri.EscapeDataString(config.Branch.Trim()).Replace("%2F", "/");

    /// <summary>The paths to read: <c>paths</c>, else <c>path</c>, trimmed of slashes; empty for the whole repository.</summary>
    private static IReadOnlyList<string> Paths(GitHubConfig config) =>
        (config.Paths is { Length: > 0 } paths ? paths : config.Path is { } single ? [single] : [])
        .Select(p => p.Trim().Trim('/'))
        .Where(p => p.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .ToList();

    /// <summary>Whether <paramref name="path"/> is one of <paramref name="filters"/> or inside one of them.</summary>
    internal static bool MatchesPaths(string path, IReadOnlyList<string> filters) =>
        filters.Count == 0 || filters.Any(f => path.Equals(f, StringComparison.Ordinal) || path.StartsWith(f + "/", StringComparison.Ordinal));

    private static async Task<string> HeadShaAsync(GitHubApi client, GitHubConfig config, CancellationToken ct)
    {
        var response = await client.GetAsync($"{RepoUrl(config)}/commits/{Ref(config)}", ct, accept: "application/vnd.github.sha");
        response.EnsureSuccess();

        var sha = response.Text.Trim();
        if (sha.Length is < 7 or > 64 || !sha.All(char.IsAsciiHexDigit))
            throw new SourceReadException("GitHub did not return a commit SHA for the branch.");
        return sha;
    }

    // =========================================================================
    // Token resolution
    // =========================================================================

    /// <summary>
    /// A GitHub source's token (C35.3), first match wins: <c>token</c> in its settings (a fine-grained token), then the
    /// project's credential (the App's installation, narrowed to this repository, which must be among those the
    /// connection may read, C35.2), then none: public repositories only, at GitHub's unauthenticated rate limit.
    /// </summary>
    private async Task<(string? Token, ConnectorCredential? Credential)> ResolveTokenAsync(Source source, GitHubConfig config, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(config.Token))
            return (config.Token, null);

        ConnectorCredential credential;
        try
        {
            credential = await _credentials.GetAsync(source.ProjectId, ConnectorType.GitHub, ct);
        }
        catch (CredentialMissingException)
        {
            return (null, null);
        }

        if (!long.TryParse(credential.AccountId, out var installationId))
            throw new CredentialRejectedException(ConnectorType.GitHub, "the stored GitHub App installation isn't valid");
        // The installation may cover more than the person who connected it can read: mint only for their repositories.
        if (GitHubAppRepositories.Refusal(credential.Settings, config.Owner!, config.Repo!) is { } refusal)
            throw new CredentialRejectedException(ConnectorType.GitHub, refusal);
        var repositoryId = GitHubAppRepositories.RepositoryId(credential.Settings, config.Owner!, config.Repo!);
        return (await _appTokens.ForRepositoryAsync(installationId, config.Owner!.Trim(), config.Repo!.Trim(), repositoryId, ct), credential);
    }

    // =========================================================================
    // Fetch modes
    // =========================================================================

    /// <summary>The file (README.md by default) or each of <c>paths</c>; a directory is listed.</summary>
    private static async Task<string> FetchFilesAsync(GitHubApi client, GitHubConfig config, CancellationToken ct)
    {
        var paths = Paths(config);
        if (paths.Count <= 1)
            return await FetchFileAsync(client, config, paths.Count == 0 ? "README.md" : paths[0], ct);

        var sb = new StringBuilder();
        var total = 0;
        foreach (var path in paths)
        {
            if (total >= MaxRepoChars)
                break;
            var content = await FetchFileAsync(client, config, path, ct);
            sb.AppendLine($"## {path}");
            sb.AppendLine(content);
            sb.AppendLine();
            total += content.Length;
        }

        return sb.ToString();
    }

    private static async Task<string> FetchFileAsync(GitHubApi client, GitHubConfig config, string path, CancellationToken ct)
    {
        var escaped = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        var url = $"{RepoUrl(config)}/contents/{escaped}";
        if (!string.IsNullOrWhiteSpace(config.Branch))
            url += $"?ref={Uri.EscapeDataString(config.Branch.Trim())}";

        var response = await client.GetAsync(url, ct);
        response.EnsureSuccess();

        var json = response.Text;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // GitHub returns file content as base64 when it's a file (not a directory)
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
        {
            var base64 = contentEl.GetString()?.Replace("\n", "") ?? string.Empty;
            var bytes = Convert.FromBase64String(base64);
            return Encoding.UTF8.GetString(bytes);
        }

        // If it's a directory listing, format the entries
        if (root.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# Directory: {path}");
            sb.AppendLine();
            foreach (var entry in root.EnumerateArray())
            {
                var name = entry.GetProperty("name").GetString();
                var type = entry.GetProperty("type").GetString();
                sb.AppendLine($"- [{type}] {name}");
            }
            return sb.ToString();
        }

        return json;
    }

    private const int MaxCommits = 20;

    /// <summary>The latest commits on the branch, or the latest that touch any of <c>paths</c>.</summary>
    private static async Task<string> FetchCommitsAsync(GitHubApi client, GitHubConfig config, CancellationToken ct)
    {
        var paths = Paths(config);
        var commits = new Dictionary<string, (DateTimeOffset Date, string Line)>(StringComparer.Ordinal);
        foreach (var path in paths.Count == 0 ? [(string?)null] : paths.Cast<string?>())
        {
            var url = $"{RepoUrl(config)}/commits?per_page={MaxCommits}";
            if (!string.IsNullOrWhiteSpace(config.Branch))
                url += $"&sha={Uri.EscapeDataString(config.Branch.Trim())}";
            if (path is not null)
                url += $"&path={Uri.EscapeDataString(path)}";

            var response = await client.GetAsync(url, ct);
            response.EnsureSuccess();

            var json = response.Text;
            using var doc = JsonDocument.Parse(json);
            foreach (var commit in doc.RootElement.EnumerateArray())
            {
                var sha = commit.GetProperty("sha").GetString() ?? "?";
                var message = commit.GetProperty("commit").GetProperty("message").GetString() ?? "";
                var dateText = commit.GetProperty("commit").GetProperty("author").GetProperty("date").GetString() ?? "";
                var author = commit.GetProperty("commit").GetProperty("author").GetProperty("name").GetString() ?? "";
                DateTimeOffset.TryParse(dateText, out var date);

                commits[sha] = (date, $"- **{sha[..Math.Min(7, sha.Length)]}** ({dateText}) by {author}\n  {message.Split('\n')[0]}");
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# Recent commits for {config.Owner}/{config.Repo}");
        if (paths.Count > 0)
            sb.AppendLine($"Paths: {string.Join(", ", paths)}");
        sb.AppendLine();
        foreach (var (_, line) in commits.Values.OrderByDescending(c => c.Date).Take(MaxCommits))
            sb.AppendLine(line);

        return sb.ToString();
    }

    private static async Task<string> FetchTreeAsync(GitHubApi client, GitHubConfig config, CancellationToken ct)
    {
        var url = $"{RepoUrl(config)}/git/trees/{Ref(config)}?recursive=1";

        var response = await client.GetAsync(url, ct);
        response.EnsureSuccess();

        var json = response.Text;
        using var doc = JsonDocument.Parse(json);

        var paths = Paths(config);
        var sb = new StringBuilder();
        sb.AppendLine($"# Repository tree for {config.Owner}/{config.Repo}");
        sb.AppendLine();

        if (doc.RootElement.TryGetProperty("tree", out var tree))
        {
            foreach (var entry in tree.EnumerateArray())
            {
                var path = entry.GetProperty("path").GetString() ?? "";
                var type = entry.GetProperty("type").GetString() ?? "";
                if (MatchesPaths(path, paths))
                    sb.AppendLine($"- [{type}] {path}");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// The latest releases (drafts excluded) as text, and as items keyed by release id. Asked for with the last
    /// check's ETag, so an unchanged list costs a 304.
    /// </summary>
    private static async Task<ConnectorFetch> FetchReleasesAsync(
        GitHubApi client, GitHubConfig config, ConnectorValidators? previous, CancellationToken ct)
    {
        var count = config.MaxItems ?? DefaultReleases;
        var ifNoneMatch = !string.IsNullOrEmpty(previous?.ETag) && EntityTagHeaderValue.TryParse(previous.ETag, out var etag)
            ? etag.ToString()
            : null;
        var response = await client.GetAsync($"{RepoUrl(config)}/releases?per_page={count}", ct, ifNoneMatch: ifNoneMatch);
        if (response.IsNotModified)
            return ConnectorFetch.Unmodified(previous?.ETag);
        response.EnsureSuccess();

        var json = response.Text;
        using var doc = JsonDocument.Parse(json);

        var sb = new StringBuilder();
        sb.AppendLine($"# Releases of {config.Owner}/{config.Repo}");
        sb.AppendLine();

        var items = new List<SourceItem>();
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
                continue;

            var id = release.GetProperty("id").GetRawText();
            var tag = String(release, "tag_name");
            var name = String(release, "name") is { Length: > 0 } n ? n : tag;
            var url = String(release, "html_url");
            var body = String(release, "body")?.Trim();
            var prerelease = release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
            DateTimeOffset? published = DateTimeOffset.TryParse(String(release, "published_at") ?? String(release, "created_at"), out var p)
                ? p
                : null;

            sb.AppendLine($"## {name}{(tag is not null && tag != name ? $" ({tag})" : "")}{(prerelease ? " (pre-release)" : "")}");
            if (published is { } date)
                sb.AppendLine($"*{date.UtcDateTime:yyyy-MM-dd HH:mm} UTC*");
            if (!string.IsNullOrEmpty(body))
                sb.AppendLine(body.Length > MaxReleaseBodyChars ? body[..MaxReleaseBodyChars] + "..." : body);
            if (url is not null)
                sb.AppendLine($"Link: {url}");
            sb.AppendLine();

            items.Add(new SourceItem(
                $"release:{id}",
                name,
                url,
                published,
                body is { Length: > MaxReleaseBodyChars } ? body[..MaxReleaseBodyChars] + "..." : body));
        }

        if (items.Count == 0)
            sb.AppendLine("*No releases.*");

        return ConnectorFetch.Content(sb.ToString(), "text/markdown", response.ETag, items: items);
    }

    private static string? String(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private const int MaxRepoFiles = 80;
    private const int MaxRepoChars = 512_000;
    private const int MaxFileSizeBytes = 100_000;
    private const int MaxArchiveBytes = 64 * 1024 * 1024;

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".ico", ".svg", ".webp", ".bmp",
        ".woff", ".woff2", ".ttf", ".eot", ".otf",
        ".zip", ".tar", ".gz", ".bz2", ".7z", ".rar",
        ".exe", ".dll", ".so", ".dylib", ".bin",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".pptx",
        ".mp3", ".mp4", ".wav", ".avi", ".mov", ".mkv",
        ".db", ".sqlite", ".lock", ".map", ".min.js", ".min.css",
        ".wasm", ".pyc", ".class", ".o", ".a",
    };

    private static readonly HashSet<string> SkipPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "vendor", "dist", "build", ".git", "__pycache__",
        "bin", "obj", ".next", ".nuxt", "coverage", ".angular",
    };

    /// <summary>
    /// The repository's text files, out of one archive of the commit. A request for each file would use up GitHub's
    /// hourly limit, and what is then missing would be stored as if the commit didn't have it.
    /// </summary>
    private static async Task<string> FetchRepoAsync(GitHubApi client, GitHubConfig config, string sha, CancellationToken ct)
    {
        try
        {
            var response = await client.GetAsync($"{RepoUrl(config)}/zipball/{sha}", ct, maxBytes: MaxArchiveBytes);
            response.EnsureSuccess();
            using var zip = ArchiveZip.Open(new MemoryStream(response.Body, writable: false));

            var paths = Paths(config);
            var files = new SortedDictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var entry in zip.Entries)
            {
                // GitHub puts everything into one folder, named after the repository and the commit.
                if (entry.FullName.EndsWith('/') || ArchiveZip.NormalizePath(entry.FullName)?.Split('/', 2) is not [_, var path])
                    continue;
                if (entry.Length <= MaxFileSizeBytes && !ArchiveZip.IsSymbolicLink(entry)
                    && MatchesPaths(path, paths) && !IsBinaryFile(path) && !IsSkippedDirectory(path))
                    files[path] = entry;
            }

            var content = new StringBuilder();
            var shown = 0;
            foreach (var (path, entry) in files)
            {
                if (shown == MaxRepoFiles || content.Length >= MaxRepoChars)
                    break;
                content.AppendLine($"## {path}");
                content.AppendLine("```");
                content.AppendLine(Encoding.UTF8.GetString(await ArchiveZip.ReadAsync(entry, MaxFileSizeBytes, ct)));
                content.AppendLine("```");
                content.AppendLine();
                shown++;
            }

            var count = shown < files.Count ? $"Showing {shown} of {files.Count} text files (capped)" : $"{files.Count} text files";
            return $"# Repository: {config.Owner}/{config.Repo}{Environment.NewLine}# {count}{Environment.NewLine}{Environment.NewLine}{content}";
        }
        catch (Exception ex) when (ex is InvalidArchiveException or OutboundException { MayWorkLater: false })
        {
            throw new SourceReadException($"The repository can't be read whole: {ex.Message} Read some of its files or folders instead.");
        }
    }

    private static bool IsBinaryFile(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        return BinaryExtensions.Contains(ext);
    }

    private static bool IsSkippedDirectory(string path)
    {
        var segments = path.Split('/');
        return segments.Any(s => SkipPaths.Contains(s));
    }

    /// <summary>
    /// GitHub's REST API through the outbound guard (C35.3): every request is a GET on <c>GitHub:ApiBaseUrl</c> with 30 s
    /// and 16 MiB (an archive 64). A 401
    /// to an App installation's token renews it once (<paramref name="renew"/>) and asks again; a 401 to the new one
    /// fails only this check, since minting just worked and reconnecting would change nothing. A rate limit makes the check
    /// Busy.
    /// </summary>
    private sealed class GitHubApi(OutboundHttp http, GitHubOptions options, string? token, Func<string, CancellationToken, Task<string>>? renew)
    {
        private string? _token = token;
        private bool _renewed;

        public async Task<OutboundResponse> GetAsync(string path, CancellationToken ct, string accept = "application/vnd.github+json",
            string? ifNoneMatch = null, int maxBytes = GitHubRequests.MaxBytes)
        {
            var headers = GitHubRequests.Headers(accept);
            if (ifNoneMatch is not null)
                headers.Add(new("If-None-Match", ifNoneMatch));
            var response = await SendAsync(path, headers, maxBytes, ct);
            if (response.Status == HttpStatusCode.Unauthorized && renew is not null && _token is not null && !_renewed)
            {
                // A cached installation token GitHub revoked before it expired: once per fetch, mint another and ask again.
                _renewed = true;
                _token = await renew(_token, ct);
                response = await SendAsync(path, headers, maxBytes, ct);
            }
            if (response.Status == HttpStatusCode.Unauthorized && renew is not null)
                throw new SourceReadException("GitHub refused the App's newly minted token (401); the next check tries again.");
            return GitHubRequests.RateLimit(response) is { } busy ? throw busy : response;
        }

        private Task<OutboundResponse> SendAsync(string path, List<KeyValuePair<string, string>> headers, int maxBytes, CancellationToken ct) =>
            http.SendAsync(new OutboundRequest(options.Api(path))
            {
                Headers = _token is null ? headers : [new("Authorization", $"Bearer {_token}"), .. headers],
                Timeout = GitHubRequests.Timeout,
                MaxBytes = maxBytes
            }, ct);
    }

    // =========================================================================
    // Config parsing
    // =========================================================================

    private static GitHubConfig? ParseConfig(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        try
        {
            return JsonSerializer.Deserialize<GitHubConfig>(raw.Trim(), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private sealed record GitHubConfig(
        string? Owner,
        string? Repo,
        string? Path,
        string[]? Paths,
        string? Branch,
        string? Mode,
        int? MaxItems,
        string? Token);
}
