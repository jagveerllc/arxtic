using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arxtic.Application.Ai.Sections;
using Arxtic.Infrastructure.AI;
using Jagveer.Platform.Runtime.Ai;
using Jagveer.Platform.Runtime.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Eval;

/// <summary>
/// The e2e stub model's rules (CONTRACTS C15), in process: a <c>block_patch</c> request gets one digit-free edit with
/// the section read as C8's <c>SectionLayout</c> reads it. In Keep current, a <c>replace</c> of the first content
/// block after a title heading, preferring a placeholder paragraph, with <c>Updated by the stub model, run
/// &lt;word&gt;.</c>; a section holding only its title heading gets that inserted after it. In Add new items, an
/// <c>insert_after</c> of its last block with <c>- Stub item &lt;word&gt;</c>. The word is a letter counter (aa, ab, …).
/// The title is the prompt's <c>Section: </c> line, and block 0 is the title when it is a heading whose Markdown,
/// without the leading #s and with whitespace collapsed, equals it case-insensitively. The edit cites the first whole
/// line of the <c>s1</c> source text (found only after <c>&lt;/section&gt;</c>), cut at a word boundary to between 8
/// and 200 characters, so it verifies under citation rule 1 and carries no figure to flag. A
/// <c>source_excerpts</c> request gets <c>{"excerpts": "&lt;the first whole line of the source&gt;"}</c> (a string).
/// Usage is 1,000 prompt and 200 output tokens. It checks the harness and the markup, not quality. Use one instance
/// per fixture: <c>n</c> counts that instance's calls, so results don't depend on how concurrent runs interleave.
/// </summary>
public sealed partial class StubAiClient : IAiClient
{
    private static readonly AiUsage Usage = new(1000, 0, 200);
    private static readonly HashSet<string> Placeholders = new(StringComparer.Ordinal) { "_Arxtic fills this in._", "*Arxtic fills this in.*", "" };
    private int _calls;

    public Task<AiAnswer> AskAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        var n = Interlocked.Increment(ref _calls);
        object reply;
        if (request.Name == BlockPatchSchema.Name)
        {
            var section = ReadSection(request.Prompt);
            var s1 = SourceText().Match(request.Prompt, section.End);
            var quote = s1.Success ? FirstLineQuote(CDataContent(s1.Value[s1.Value.IndexOf("<text>", StringComparison.Ordinal)..])) : null;
            var (op, block, markdown) = ChooseEdit(section, n);
            reply = section.Blocks.Count == 0
                ? new { changed = false, summary = "", edits = Array.Empty<object>() }
                : new
                {
                    changed = true,
                    summary = "Updated by the stub model.",
                    edits = new object[]
                    {
                        new { op, block, markdown, citations = quote is null ? [] : new[] { new { source = "s1", quote } } }
                    }
                };
        }
        else
        {
            var at = request.Prompt.IndexOf("The source:", StringComparison.Ordinal);
            var source = at >= 0 ? CDataContent(request.Prompt[at..]) : string.Empty;
            reply = new { excerpts = FirstLine(source) };
        }

        var json = JsonSerializer.SerializeToElement(reply);
        return Task.FromResult(new AiAnswer(json, Usage));
    }

    internal sealed record StubBlock(string Id, string Type, string Markdown);

    internal sealed record StubSection(bool AddItems, string? Title, List<StubBlock> Blocks, int End);

    /// <summary>The edit for a section (C15): its op, the block it targets, and its Markdown.</summary>
    internal static (string Op, string Block, string Markdown) ChooseEdit(StubSection section, int n)
    {
        if (section.Blocks.Count == 0)
            return ("replace", "", "");
        if (section.AddItems)
            return ("insert_after", section.Blocks[^1].Id, $"- Stub item {Word(n)}");
        var content = IsTitle(section.Blocks[0], section.Title) ? section.Blocks.Skip(1).ToList() : section.Blocks;
        var target = content.FirstOrDefault(IsPlaceholder) ?? content.FirstOrDefault();
        var markdown = $"Updated by the stub model, run {Word(n)}.";
        return target is null ? ("insert_after", section.Blocks[0].Id, markdown) : ("replace", target.Id, markdown);
    }

    /// <summary>A heading whose text (its Markdown without the leading #s) equals the title, whitespace collapsed, case-insensitively.</summary>
    internal static bool IsTitle(StubBlock block, string? title) =>
        title is not null && block.Type == "heading" &&
        string.Equals(Collapse(LeadingHashes().Replace(block.Markdown, "")), Collapse(title), StringComparison.OrdinalIgnoreCase);

    /// <summary>An exact placeholder paragraph, or an empty one (C8).</summary>
    internal static bool IsPlaceholder(StubBlock block) => block.Type == "paragraph" && Placeholders.Contains(block.Markdown.Trim());

    private static string Collapse(string text) => Whitespace().Replace(text.Trim(), " ");

    /// <summary>The n-th word of the letter counter: aa, ab, … az, ba, … zz, baa, …</summary>
    internal static string Word(int n)
    {
        var letters = string.Empty;
        var k = n - 1;
        do
        {
            letters = (char)('a' + k % 26) + letters;
            k /= 26;
        } while (k > 0);
        return letters.PadLeft(2, 'a');
    }

    /// <summary>
    /// The prompt's section: whether it is Add new items, its title (the last <c>Section: </c> line that the
    /// <c>Instruction: </c> line follows, with <c>&amp;amp; &amp;lt; &amp;gt;</c> undone), its blocks in order with
    /// their type and Markdown, and where the element ends. Blocks are read one by one through their CDATA, so Markdown
    /// can't pass for markup. (Ids are attribute-escaped; the fixtures' are plain.)
    /// </summary>
    internal static StubSection ReadSection(string prompt)
    {
        var blocks = new List<StubBlock>();
        var open = SectionOpen().Match(prompt);
        if (!open.Success)
            return new StubSection(false, null, blocks, prompt.Length);
        var title = TitleLine().Matches(prompt[..open.Index]).LastOrDefault()?.Groups[1].Value
            .Replace("&lt;", "<", StringComparison.Ordinal).Replace("&gt;", ">", StringComparison.Ordinal).Replace("&amp;", "&", StringComparison.Ordinal);
        var at = open.Index + open.Length;
        while (BlockOpen().Match(prompt, at) is { Success: true } block)
        {
            at = block.Index + block.Length;
            var markdown = new System.Text.StringBuilder();
            while (string.CompareOrdinal(prompt, at, "<![CDATA[", 0, 9) == 0)
            {
                var end = prompt.IndexOf("]]>", at + 9, StringComparison.Ordinal);
                if (end < 0)
                {
                    at = prompt.Length;
                    break;
                }
                markdown.Append(prompt, at + 9, end - at - 9);
                at = end + 3;
            }
            blocks.Add(new StubBlock(block.Groups[1].Value, block.Groups[2].Value, markdown.ToString()));
            if (string.CompareOrdinal(prompt, at, "</block>", 0, 8) != 0)
                break;
            at += 8;
        }
        if (SectionClose().Match(prompt, at) is { Success: true } close)
            at = close.Index + close.Length;
        return new StubSection(open.Groups[1].Value == "AddItems", title, blocks, at);
    }

    /// <summary>The first non-empty line, trimmed.</summary>
    internal static string FirstLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? string.Empty;

    /// <summary>
    /// The first whole line, cut at a word boundary to at most 200 characters; lines are added while it is shorter
    /// than 8. Null when the text has no such quote.
    /// </summary>
    internal static string? FirstLineQuote(string text)
    {
        var quote = string.Empty;
        foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            quote = quote.Length == 0 ? line : $"{quote} {line}";
            if (quote.Length >= 8)
                break;
        }
        if (quote.Length > 200)
        {
            var cut = quote.LastIndexOf(' ', 200);
            quote = cut >= 8 ? quote[..cut] : string.Empty;
        }
        return quote.Length >= 8 ? quote : null;
    }

    /// <summary>The content of the first CDATA element in <paramref name="text"/>, joining a split <c>]]&gt;</c> back up.</summary>
    internal static string CDataContent(string text)
    {
        var match = CDataRun().Match(text);
        return match.Success ? string.Concat(match.Groups[1].Captures.Select(c => c.Value)) : string.Empty;
    }

    [GeneratedRegex(@"(?:<!\[CDATA\[([\s\S]*?)\]\]>)+")]
    private static partial Regex CDataRun();

    [GeneratedRegex(@"<section id=""[^""]*"" mode=""([^""]*)""[^>]*>")]
    private static partial Regex SectionOpen();

    /// <summary>A block's opening tag exactly where the match starts (<c>\G</c>), after any whitespace.</summary>
    [GeneratedRegex(@"\G\s*<block id=""([^""]*)""(?: type=""([^""]*)"")?[^>]*>")]
    private static partial Regex BlockOpen();

    [GeneratedRegex(@"\G\s*</section>")]
    private static partial Regex SectionClose();

    [GeneratedRegex(@"^Section: (.*)\r?\n(?=Instruction: )", RegexOptions.Multiline)]
    private static partial Regex TitleLine();

    [GeneratedRegex(@"^\s*#+")]
    private static partial Regex LeadingHashes();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex("""<source key="s1"[^>]*>\s*<text>(?:<!\[CDATA\[[\s\S]*?\]\]>)+</text>""")]
    private static partial Regex SourceText();
}

/// <summary>
/// Answers every section run of a fixture with its reference patch, so a run with it checks that the fixtures and
/// the scoring agree (every metric should be 100%). Summary requests get a fixed excerpt.
/// </summary>
public sealed class OracleAiClient(Fixture fixture) : IAiClient
{
    private static readonly AiUsage Usage = new(0, 0, 0);

    public Task<AiAnswer> AskAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        var json = request.Name == BlockPatchSchema.Name
            ? fixture.Expect.Reference!.Value
            : JsonSerializer.SerializeToElement(new { excerpts = "[oracle excerpts]" });
        var error = ToolSchema.FindError(json, request.Schema);
        if (error is not null)
            throw new AiAnswerException($"{fixture.Id}: the reference patch doesn't fit the schema: {error}", Usage);
        return Task.FromResult(new AiAnswer(json, Usage));
    }
}

/// <summary>
/// Retries rate limits, overloads and timeouts with backoff, so a long eval survives a busy provider. Other errors
/// (and <see cref="AiAnswerException"/>) pass through.
/// </summary>
public sealed class RetryingAiClient(IAiClient inner, int attempts, TimeSpan firstDelay) : IAiClient
{
    public int Retries => _retries;
    private int _retries;

    public Task<AiAnswer> AskAsync(AiRequest request, CancellationToken cancellationToken = default) =>
        RunAsync(() => inner.AskAsync(request, cancellationToken), cancellationToken);

    private async Task<T> RunAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        var delay = firstDelay;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (Exception e) when (attempt < attempts && IsTransient(e))
            {
                Interlocked.Increment(ref _retries);
                Console.Error.WriteLine($"  transient error ({e.Message.Split('\n')[0]}); retrying in {delay.TotalSeconds:0}s");
                await Task.Delay(delay, cancellationToken);
                delay *= 3;
            }
        }
    }

    /// <summary>A per-day quota won't recover by waiting minutes, so it isn't retried.</summary>
    private static bool IsTransient(Exception e) => e switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } when e.Message.Contains("PerDay", StringComparison.Ordinal) => false,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout } => true,
        HttpRequestException { StatusCode: null } => true,
        TaskCanceledException or TimeoutException => true,
        _ => false
    };
}

/// <summary>A run recorded in a report: the model's patch (or the error), and the tokens it took.</summary>
public sealed record RecordedRun(JsonElement? Patch, string? Error, AiUsage? Usage, AiUsage? SummaryUsage);

/// <summary>
/// Answers each fixture with the patch a recorded run returned (from a report's JSON, pass 1), so a changed
/// validator or scoring can be applied to earlier model output without calling the model again.
/// </summary>
public sealed class ReplayAiClient(Fixture fixture, RecordedRun? run) : IAiClient
{
    public Task<AiAnswer> AskAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Name != BlockPatchSchema.Name)
        {
            var excerpts = JsonSerializer.SerializeToElement(new { excerpts = "[replayed]" });
            return Task.FromResult(new AiAnswer(excerpts, run?.SummaryUsage));
        }
        if (run is null)
            throw new AiAnswerException($"{fixture.Id}: the report has no run of this fixture", null);
        if (run.Error is not null || run.Patch is not { } patch)
            throw new AiAnswerException($"recorded run failed: {run.Error}", run.Usage);
        return Task.FromResult(new AiAnswer(patch, run.Usage));
    }

    /// <summary>Reads pass 1 of a report: the patch rebuilt from its edits.</summary>
    public static Dictionary<string, RecordedRun> Load(string reportPath)
    {
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        var runs = new Dictionary<string, RecordedRun>();
        foreach (var result in report.RootElement.GetProperty("results").EnumerateArray())
        {
            if (result.TryGetProperty("pass", out var pass) && pass.GetInt32() != 1)
                continue;
            var error = result.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            runs[result.GetProperty("id").GetString()!] = new RecordedRun(
                error is null ? Patch(result) : null, error, Usage(result, "usage"), Usage(result, "summaryUsage"));
        }
        return runs;
    }

    private static JsonElement? Patch(JsonElement result)
    {
        if (!result.TryGetProperty("patch", out var patch) || patch.ValueKind != JsonValueKind.Object)
            return null;
        var edits = patch.GetProperty("edits").EnumerateArray().Select(edit => new
        {
            op = edit.GetProperty("op").GetString(),
            block = edit.GetProperty("block").GetString(),
            markdown = edit.TryGetProperty("markdown", out var md) && md.ValueKind == JsonValueKind.String ? md.GetString() : null,
            citations = edit.GetProperty("citations").EnumerateArray()
                .Select(c => new { source = c.GetProperty("key").GetString(), quote = c.GetProperty("quote").GetString() }).ToArray()
        }).ToArray();
        return JsonSerializer.SerializeToElement(new
        {
            changed = edits.Length > 0 || patch.GetProperty("changed").GetBoolean(),
            summary = patch.GetProperty("summary").GetString(),
            edits
        });
    }

    private static AiUsage? Usage(JsonElement result, string property) =>
        result.TryGetProperty(property, out var usage) && usage.ValueKind == JsonValueKind.Object
            ? new AiUsage(usage.GetProperty("promptTokens").GetInt64(), 0, usage.GetProperty("outputTokens").GetInt64())
            : null;
}

/// <summary>A real provider, set up from the command line's options as the app is from <c>Ai:*</c>.</summary>
public sealed class RealModel : IDisposable
{
    private readonly ServiceProvider _services;

    private RealModel(ServiceProvider services, string name)
    {
        _services = services;
        Name = name;
        Client = new RetryingAiClient(new Resolving(services), attempts: 4, firstDelay: TimeSpan.FromSeconds(10));
    }

    public string Name { get; }

    public RetryingAiClient Client { get; }

    public static bool Offers(string provider) => provider is "gemini" or "vertex" or "openai" or "anthropic";

    /// <summary>Null, with the reason on the error output, when a setting is missing or wrong.</summary>
    public static RealModel? Create(IReadOnlyDictionary<string, string?> options, string provider)
    {
        var keyVariable = options.GetValueOrDefault("api-key-env") ?? "ARXTIC_EVAL_API_KEY";
        var settings = new Dictionary<string, string?>
        {
            ["Ai:Provider"] = provider,
            ["Ai:ApiKey"] = Environment.GetEnvironmentVariable(keyVariable),
        };
        foreach (var (option, key) in new[] { ("model", "Model"), ("thinking", "ThinkingLevel"), ("base-url", "BaseUrl"), ("project", "ProjectId"), ("location", "Location") })
        {
            if (options.GetValueOrDefault(option) is { } value)
                settings[$"Ai:{key}"] = value;
        }
        var services = new ServiceCollection()
            .AddLogging(builder => builder.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning))
            .AddArxticAi(new ConfigurationBuilder().AddInMemoryCollection(settings).Build())
            .BuildServiceProvider();
        try
        {
            return new RealModel(services, services.GetRequiredService<AiModels>().Default.Id);
        }
        catch (OptionsValidationException e)
        {
            Console.Error.WriteLine($"{e.Message} (the key is read from ${keyVariable})");
            services.Dispose();
            return null;
        }
    }

    public void Dispose() => _services.Dispose();

    /// <summary>The typed client is made for each call, as the app's scoped services do.</summary>
    private sealed class Resolving(IServiceProvider services) : IAiClient
    {
        public Task<AiAnswer> AskAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            services.GetRequiredService<IAiClient>().AskAsync(request, cancellationToken);
    }
}
