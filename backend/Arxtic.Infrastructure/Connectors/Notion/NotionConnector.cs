using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Connectors.Notion;

/// <summary>
/// A Notion page or database (CONTRACTS C37), through the project's Notion credential: a pasted internal integration
/// token or, when <c>Sources:Notion</c> has an OAuth client, an OAuth token.
/// <list type="bullet">
/// <item><b>A page</b> is always read (its change signal is the content hash): <c>GET /v1/pages/{id}</c> for its title,
/// then <c>GET /v1/blocks/{id}/children</c> 100 at a time, into children to depth 3 (a table's rows always), at most
/// <see cref="MaxBlocks"/> blocks, <see cref="MaxBlockCalls"/> calls and <see cref="PageBudget"/>, then cut with a marker
/// (so a slow Notion cuts the page rather than timing the check out). Child pages and databases show their titles only;
/// containers (columns, synced blocks) use a level of the depth like any block.</item>
/// <item><b>A database</b> is read through its data source (the pinned version's model):
/// <c>GET /v1/databases/{id}</c> for the first data source (an ID that is a data source's is read directly),
/// <c>GET /v1/data_sources/{id}</c> for its properties, then one <c>POST …/query</c> with the filter, the sorts
/// (<c>last_edited_time</c> descending by default), <c>page_size = maxItems</c> and <c>filter_properties</c> naming the
/// title and up to <see cref="MoreProperties"/> more (by name, in ordinal order). The validator is
/// <c>notion:&lt;SHA-256 of the data source's last edit, the columns, and each row's id:last_edited_time&gt;</c>; each
/// row is an item keyed <c>notion:&lt;pageId&gt;</c>.</item>
/// <item>A 401 refreshes an OAuth token once (else the credential needs reconnecting); a 429 postpones the check;
/// <see cref="INotionPacer"/> keeps requests to 3 a second per credential. Errors never hold Notion's own text.</item>
/// </list>
/// </summary>
public sealed class NotionConnector(
    NotionApi api,
    ICredentialAccess credentials,
    TimeProvider time,
    ILogger<NotionConnector> logger) : ISourceConnector
{
    private const string ProviderName = "Notion";

    /// <summary>The most blocks read from one page.</summary>
    public const int MaxBlocks = 1000;

    /// <summary>The most children calls for one page: at 3 a second they fit well inside the check's 2 minutes.</summary>
    public const int MaxBlockCalls = 200;

    /// <summary>
    /// The longest a page's blocks are read for: well inside the check's 2 minutes, since the calls are sequential and
    /// paced (200 calls at 600 ms each would take them all).
    /// </summary>
    public static readonly TimeSpan PageBudget = TimeSpan.FromSeconds(80);

    /// <summary>How deep a page's blocks are read: its own (1), their children (2) and theirs (3).</summary>
    public const int MaxDepth = 3;

    /// <summary>Properties shown besides the title, in the table and in each row's item.</summary>
    public const int MoreProperties = 7;

    /// <summary>Property types that hold nothing to read.</summary>
    private static readonly HashSet<string> SkippedTypes = ["button"];

    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        var (settings, invalid) = NotionSettings.Parse(source.ConnectionConfig);
        if (settings is null)
            throw new SourceReadException(invalid!);

        var session = new Session(credentials, await credentials.GetAsync(source.ProjectId, ConnectorType.Notion, cancellationToken));
        return settings.Mode == NotionMode.Page
            ? await PageAsync(session, settings, source, cancellationToken)
            : await DatabaseAsync(session, settings, previous, source, cancellationToken);
    }

    public string? ValidateConfig(string? connectionConfig) => NotionSettings.Parse(connectionConfig).Error;

    /// <summary>Notion's address is the server's, and the settings hold no secret.</summary>
    public string? Destination(string? connectionConfig) => null;

    public ConnectorDescriptor Describe() => new(
        ConnectorType.Notion, ProviderName, ConnectorGroup.Docs, CredentialProvider: "notion", CredentialNeed.Required,
        api.Options.Configured ? [CredentialKind.Token, CredentialKind.OAuth] : [CredentialKind.Token],
        [
            new ConfigField("mode", "Read", ConfigFieldKind.Select, Required: true,
                Help: "A page's text, or a database's rows.", Options: ["page", "database"]),
            new ConfigField("page", "Page", ConfigFieldKind.Text, Required: true,
                Help: "The page's URL (Share, then Copy link) or its ID. Share the page with the integration first.",
                Placeholder: "https://www.notion.so/…", MaxLength: NotionSettings.MaxReferenceChars, ShowWhen: "mode=page"),
            new ConfigField("database", "Database", ConfigFieldKind.Text, Required: true,
                Help: "The database's URL or its ID. Share the database with the integration first.",
                Placeholder: "https://www.notion.so/…", MaxLength: NotionSettings.MaxReferenceChars, ShowWhen: "mode=database"),
            new ConfigField("filter", "Filter", ConfigFieldKind.Json, Required: false,
                Help: "A filter in Notion's own JSON, as its API documents for querying a data source. Every row when empty.",
                ShowWhen: "mode=database"),
            new ConfigField("sorts", "Sorts", ConfigFieldKind.Json, Required: false,
                Help: "Sorts in Notion's own JSON (a list). The most recently edited first when empty.",
                ShowWhen: "mode=database"),
            new ConfigField("maxItems", "Most rows", ConfigFieldKind.Number, Required: false,
                Help: $"{NotionSettings.DefaultMaxItems} when empty.", Min: 1, Max: NotionSettings.MaxItemsLimit, ShowWhen: "mode=database")
        ],
        HookModes: [], AppHook: false, ListsItems: true, CheckInterval.Hourly, Available: true);

    // ---- Pages ----

    private async Task<ConnectorFetch> PageAsync(Session session, NotionSettings settings, Source source, CancellationToken ct)
    {
        var page = await session.CallAsync(t => api.GetAsync(t, session.PaceKey, $"pages/{settings.Id}", ct), "page", ct);
        if (InTrash(page))
            throw new SourceReadException("The Notion page is in the trash.");

        var reading = new BlockReading { Deadline = time.GetUtcNow() + PageBudget };
        var blocks = await ChildrenAsync(session, settings.Id, depth: 1, reading, ct);
        var body = NotionMarkdown.Blocks(blocks);
        var title = PageTitle(page);

        var text = new StringBuilder();
        if (!string.IsNullOrEmpty(title))
            text.Append("# ").Append(title).Append("\n\n");
        text.Append(body.Length == 0 ? "This Notion page is empty." : body);
        if (reading.Cut)
            text.Append(string.Create(CultureInfo.InvariantCulture,
                $"\n\n[Arxtic read the first {reading.Blocks} blocks of this page; the rest is left out.]"));
        logger.LogDebug("Notion source {SourceId}: {Blocks} blocks in {Calls} calls", source.Id, reading.Blocks, reading.Calls);
        return ConnectorFetch.Content(text.ToString(), "text/markdown");
    }

    private sealed class BlockReading
    {
        public DateTimeOffset Deadline;
        public int Blocks;
        public int Calls;
        public bool Cut;
    }

    /// <summary>A block's children, in order, with theirs read to <see cref="MaxDepth"/> within the caps.</summary>
    private async Task<IReadOnlyList<NotionBlock>> ChildrenAsync(Session session, string blockId, int depth, BlockReading reading, CancellationToken ct)
    {
        var raw = new List<JsonElement>();
        string? cursor = null;
        do
        {
            if (reading.Calls >= MaxBlockCalls || reading.Blocks >= MaxBlocks || time.GetUtcNow() >= reading.Deadline)
            {
                reading.Cut = true;
                break;
            }
            reading.Calls++;
            var path = $"blocks/{Uri.EscapeDataString(blockId)}/children?page_size=100"
                       + (cursor is null ? "" : $"&start_cursor={Uri.EscapeDataString(cursor)}");
            var list = await session.CallAsync(t => api.GetAsync(t, session.PaceKey, path, ct), depth == 1 ? "page" : "block", ct);
            foreach (var block in Results(list))
            {
                if (reading.Blocks >= MaxBlocks)
                {
                    reading.Cut = true;
                    break;
                }
                reading.Blocks++;
                raw.Add(block);
            }
            cursor = list.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True ? NotionApi.String(list, "next_cursor") : null;
        } while (cursor is not null && !reading.Cut);

        var blocks = new List<NotionBlock>(raw.Count);
        foreach (var block in raw)
        {
            var type = NotionApi.String(block, "type");
            var hasChildren = block.TryGetProperty("has_children", out var h) && h.ValueKind == JsonValueKind.True;
            // A table's rows are its children: read them at any depth. A child page or database is a document of its
            // own: only its title shows.
            var read = hasChildren && NotionApi.String(block, "id") is { Length: > 0 } id
                       && type is not ("child_page" or "child_database" or "meeting_notes" or "transcription")
                       && (depth < MaxDepth || type == "table")
                       && !reading.Cut;
            blocks.Add(new NotionBlock(block, read ? await ChildrenAsync(session, NotionApi.String(block, "id")!, depth + 1, reading, ct) : []));
        }
        return blocks;
    }

    private static string? PageTitle(JsonElement page)
    {
        if (!page.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in properties.EnumerateObject())
            if (NotionApi.String(property.Value, "type") == "title")
                return property.Value.TryGetProperty("title", out var title) ? NotionApi.OneLine(NotionMarkdown.PlainText(title)) : null;
        return null;
    }

    // ---- Databases ----

    private async Task<ConnectorFetch> DatabaseAsync(
        Session session, NotionSettings settings, ConnectorValidators? previous, Source source, CancellationToken ct)
    {
        var (dataSourceId, title) = await DataSourceAsync(session, settings.Id, ct);
        var dataSource = await session.CallAsync(t => api.GetAsync(t, session.PaceKey, $"data_sources/{Uri.EscapeDataString(dataSourceId)}", ct), "database", ct);
        if (InTrash(dataSource))
            throw new SourceReadException("The Notion database is in the trash.");
        title ??= NotionApi.OneLine(NotionMarkdown.PlainText(dataSource.TryGetProperty("title", out var t) ? t : default));
        var (titleProperty, columns) = Columns(dataSource);

        var body = new JsonObject
        {
            ["sorts"] = settings.Sorts?.DeepClone() ?? new JsonArray(new JsonObject { ["timestamp"] = "last_edited_time", ["direction"] = "descending" }),
            ["page_size"] = settings.MaxItems,
            ["result_type"] = "page"
        };
        if (settings.Filter is not null)
            body["filter"] = settings.Filter.DeepClone();
        var query = string.Join('&', new[] { titleProperty }.Concat(columns).OfType<string>()
            .Select(name => $"filter_properties={Uri.EscapeDataString(name)}"));
        var path = $"data_sources/{Uri.EscapeDataString(dataSourceId)}/query" + (query.Length == 0 ? "" : "?" + query);
        var answer = await session.CallAsync(t => api.PostAsync(t, session.PaceKey, path, (JsonObject)body.DeepClone(), ct), "query", ct);

        var rows = Results(answer).Where(r => NotionApi.String(r, "object") == "page").Take(settings.MaxItems).ToList();
        var validator = Validator(dataSource, titleProperty, columns, rows);
        if (previous?.ETag == validator)
            return ConnectorFetch.Unmodified(validator);

        var items = new List<SourceItem>(rows.Count);
        var table = new StringBuilder();
        var headers = new[] { titleProperty ?? "Title" }.Concat(columns).ToList();
        table.Append("| ").AppendJoin(" | ", headers.Select(NotionMarkdown.Cell)).Append(" |\n")
            .Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", headers.Count))).Append('\n');
        foreach (var row in rows)
        {
            var properties = row.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
            string Value(string? name) =>
                name is not null && properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(name, out var value)
                    ? NotionMarkdown.PropertyValue(value)
                    : "";
            var rowTitle = Value(titleProperty);
            var values = columns.Select(Value).ToList();
            table.Append("| ").AppendJoin(" | ", new[] { rowTitle }.Concat(values)).Append(" |\n");

            if (NotionApi.String(row, "id") is not { Length: > 0 and <= 100 } id)
                throw new SourceReadException("Notion's answer holds a row without an ID.");
            var lines = columns.Zip(values).Where(c => c.Second.Length > 0).Select(c => $"{NotionMarkdown.Cell(c.First)}: {c.Second.Replace("\\|", "|")}");
            items.Add(new SourceItem(
                $"notion:{id}",
                rowTitle.Length == 0 ? "Untitled" : rowTitle.Replace("\\|", "|"),
                NotionMarkdown.SafeUrl(NotionApi.String(row, "url")) is { } url && url.StartsWith("http", StringComparison.Ordinal) ? url : null,
                ParseTime(NotionApi.String(row, "created_time")),
                string.Join('\n', lines)));
        }

        logger.LogDebug("Notion source {SourceId}: {Rows} rows", source.Id, rows.Count);
        var text = new StringBuilder();
        if (!string.IsNullOrEmpty(title))
            text.Append("# ").Append(title).Append("\n\n");
        text.Append(rows.Count == 0 ? "No rows in this Notion database match these settings." : table.ToString().TrimEnd('\n'));
        return ConnectorFetch.Content(text.ToString(), "text/markdown", etag: validator, items: items);
    }

    /// <summary>
    /// The data source to query for <paramref name="id"/>: a database's first, or <paramref name="id"/> itself when it
    /// is a data source's. Also the database's title, when read.
    /// </summary>
    private async Task<(string DataSourceId, string? Title)> DataSourceAsync(Session session, string id, CancellationToken ct)
    {
        JsonElement database;
        try
        {
            database = await session.CallAsync(t => api.GetAsync(t, session.PaceKey, $"databases/{Uri.EscapeDataString(id)}", ct), "database", ct,
                passNotFound: true);
        }
        catch (NotionApiException notFound) when (notFound.Refusal == NotionRefusal.NotFound)
        {
            // A data source's own ID (Notion shows one per source of a multi-source database).
            return (id, null);
        }
        if (InTrash(database))
            throw new SourceReadException("The Notion database is in the trash.");
        var first = database.TryGetProperty("data_sources", out var sources) && sources.ValueKind == JsonValueKind.Array
            ? sources.EnumerateArray().Select(s => NotionApi.String(s, "id")).FirstOrDefault(s => !string.IsNullOrEmpty(s))
            : null;
        if (first is null || first.Length > 100)
            throw new SourceReadException("The Notion database has no data source this integration can read.");
        var title = database.TryGetProperty("title", out var t) ? NotionApi.OneLine(NotionMarkdown.PlainText(t)) : null;
        return (first, string.IsNullOrEmpty(title) ? null : title);
    }

    /// <summary>The title property's name, and up to <see cref="MoreProperties"/> others by name in ordinal order.</summary>
    private static (string? Title, List<string> Columns) Columns(JsonElement dataSource)
    {
        if (!dataSource.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return (null, []);
        string? title = null;
        var others = new List<string>();
        foreach (var property in properties.EnumerateObject())
        {
            var type = NotionApi.String(property.Value, "type");
            if (type == "title")
                title ??= property.Name;
            else if (type is not null && !SkippedTypes.Contains(type) && property.Name.Length is > 0 and <= 200)
                others.Add(property.Name);
        }
        others.Sort(StringComparer.Ordinal);
        return (title, others.Take(MoreProperties).ToList());
    }

    private static string Validator(JsonElement dataSource, string? title, IReadOnlyList<string> columns, IReadOnlyList<JsonElement> rows)
    {
        var lines = new StringBuilder()
            .Append(NotionApi.String(dataSource, "last_edited_time")).Append('\n')
            .Append(title).Append('\n')
            .AppendJoin('\u001f', columns).Append('\n');
        foreach (var row in rows)
            lines.Append(NotionApi.String(row, "id")).Append(':').Append(NotionApi.String(row, "last_edited_time")).Append('\n');
        return "notion:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lines.ToString())));
    }

    // ---- Shared ----

    private static IEnumerable<JsonElement> Results(JsonElement list) =>
        list.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array
            ? results.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object)
            : throw new SourceReadException("Notion's answer has no results list.");

    private static bool InTrash(JsonElement element) =>
        (element.TryGetProperty("in_trash", out var trash) && trash.ValueKind == JsonValueKind.True)
        || (element.TryGetProperty("archived", out var archived) && archived.ValueKind == JsonValueKind.True);

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time
            : null;

    /// <summary>One fetch's account. A refused token is renewed, or the account has to be connected again.</summary>
    private sealed class Session(ICredentialAccess credentials, ConnectorCredential credential)
    {
        private ConnectorCredential _credential = credential;

        public string PaceKey => _credential.Id.ToString();

        /// <param name="what">What the call reads, for the failure's message: page, block, database or query.</param>
        /// <param name="passNotFound">Let a 404 through as a <see cref="NotionApiException"/>, for the caller to judge.</param>
        public async Task<JsonElement> CallAsync(Func<string, Task<JsonElement>> call, string what, CancellationToken ct, bool passNotFound = false)
        {
            while (true)
            {
                try
                {
                    return await call(_credential.AccessToken);
                }
                catch (NotionApiException refused) when (refused.Refusal == NotionRefusal.Unauthorized)
                {
                    _credential = await credentials.RenewAsync(_credential, ct);
                }
                catch (NotionApiException refused) when (refused.Refusal == NotionRefusal.RateLimited)
                {
                    throw SourceBusyException.RateLimited(ProviderName, refused.Wait);
                }
                catch (NotionApiException refused) when (!(passNotFound && refused.Refusal == NotionRefusal.NotFound))
                {
                    throw new SourceReadException(Explain(refused, what));
                }
            }
        }

        private static string Explain(NotionApiException refused, string what)
        {
            var thing = what switch { "query" or "database" => "database", "block" => "page's blocks", _ => "page" };
            return refused.Refusal switch
            {
                NotionRefusal.NotFound => $"Notion answered 404: the {thing} is gone, or isn't shared with this integration.",
                NotionRefusal.Forbidden => $"Notion answered 403: this integration can't read the {thing}.",
                NotionRefusal.Invalid when what == "query" =>
                    $"Notion refused the database query ({refused.Error ?? "400"}): check the filter and sorts.",
                _ => refused.Message
            };
        }
    }
}
