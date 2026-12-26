using System.Diagnostics;
using Arxtic.Eval;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging;

// The AI patch eval: runs the fixtures through the section run code and scores the patches (eval/README.md).
//
//   dotnet run --project eval/Arxtic.Eval -- --provider stub
//   dotnet run --project eval/Arxtic.Eval -- --provider oracle --enforce
//   ARXTIC_EVAL_API_KEY=... dotnet run --project eval/Arxtic.Eval -- --provider gemini --model gemini-3.5-flash-lite

const string Usage = """
    Usage: dotnet run --project eval/Arxtic.Eval -- [options]

      --provider <name>     stub (default), oracle, replay, gemini, vertex, openai or anthropic
      --replay <report>     replay: re-score the patches recorded in a report's JSON (pass 1)
      --model <name>        Ai:Model (the provider default when omitted)
      --thinking <level>    Ai:ThinkingLevel (gemini, vertex): minimal, low, medium or high
      --base-url <url>      Ai:BaseUrl (openai, anthropic)
      --project <id>        Ai:ProjectId (vertex); --location <region> Ai:Location
      --api-key-env <var>   environment variable holding Ai:ApiKey (default ARXTIC_EVAL_API_KEY)
      --suite <name>        sections (default), assistant (eval/fixtures/assistant, the assistant's loop) or answers
                            (eval/fixtures/answers, Ask your workspace)
      --fixtures <dir>      fixture directory (default eval/fixtures, eval/fixtures/assistant or eval/fixtures/answers)
      --filter <text>       only fixtures whose id or category contains the text
      --ids <a,b,...>       only these fixtures
      --repeat <n>          passes over the fixtures (default 1)
      --concurrency <n>     runs at once (default 2)
      --source-budget <n>   tokens per source (default 6000, as LiveSections:SourceTokenBudget)
      --out <dir>           report directory (default eval/out)
      --label <text>        report name (default <provider>-<model>)
      --enforce             exit 2 when a threshold isn't met
      --fail-on-error       exit 3 when a run fails (provider error or invalid output)
      --print-prompt <id>   print the request built for one fixture, then exit
    """;

var options = ParseArguments(args);
if (options is null)
{
    Console.Error.WriteLine(Usage);
    return 1;
}

var repoRoot = FindRepoRoot();
var fixturesDir = options.GetValueOrDefault("fixtures") ?? Path.Combine(repoRoot, "eval", "fixtures");
var outDir = options.GetValueOrDefault("out") ?? Path.Combine(repoRoot, "eval", "out");
var provider = options.GetValueOrDefault("provider") ?? "stub";
var model = options.GetValueOrDefault("model");
var repeat = int.Parse(options.GetValueOrDefault("repeat") ?? "1");
var concurrency = int.Parse(options.GetValueOrDefault("concurrency") ?? "2");
var sourceBudget = int.Parse(options.GetValueOrDefault("source-budget") ?? "6000");
var filter = options.GetValueOrDefault("filter");
var ids = options.GetValueOrDefault("ids")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet();

// ---- The assistant suite: its own fixtures, loop and scorer (AssistantEval.cs) ----
if (options.GetValueOrDefault("suite") is "assistant")
    return await AssistantSuite.RunAsync(options, repoRoot, outDir, provider, sourceBudget, concurrency, filter, ids);
// ---- The answers suite: Ask your workspace's retrieval and answerer (AnswersEval.cs) ----
if (options.GetValueOrDefault("suite") is "answers")
    return await AnswersSuite.RunAsync(options, repoRoot, outDir, provider, concurrency, filter, ids);
if (options.GetValueOrDefault("suite") is { } suiteName && suiteName != "sections")
{
    Console.Error.WriteLine($"Unknown suite '{suiteName}'.");
    return 1;
}

List<Fixture> fixtures;
try
{
    fixtures = FixtureLoader.Load(fixturesDir)
        .Where(f => filter is null || f.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) || f.Category.Equals(filter, StringComparison.OrdinalIgnoreCase))
        .Where(f => ids is null || ids.Contains(f.Id))
        .ToList();
    if (ids is not null && ids.Except(fixtures.Select(f => f.Id)).ToList() is { Count: > 0 } unknown)
    {
        Console.Error.WriteLine($"Unknown fixture ids: {string.Join(", ", unknown)}");
        return 1;
    }
}
catch (Exception e) when (e is InvalidDataException or DirectoryNotFoundException)
{
    Console.Error.WriteLine($"Invalid fixtures: {e.Message}");
    return 1;
}
if (fixtures.Count == 0)
{
    Console.Error.WriteLine($"No fixtures in {fixturesDir}{(filter is null ? "" : $" match '{filter}'")}.");
    return 1;
}

using var loggers = LoggerFactory.Create(builder => builder.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
RealModel? real = null;
Func<Fixture, IAiClient> clientFor;
switch (provider)
{
    case "stub":
        // One stub per fixture run, so its call numbers don't depend on how concurrent runs interleave.
        clientFor = _ => new StubAiClient();
        break;
    case "oracle":
        clientFor = fixture => new OracleAiClient(fixture);
        break;
    case "replay":
        if (options.GetValueOrDefault("replay") is not { } replayPath || !File.Exists(replayPath))
        {
            Console.Error.WriteLine("--provider replay needs --replay <report.json>.");
            return 1;
        }
        var recorded = ReplayAiClient.Load(replayPath);
        clientFor = fixture => new ReplayAiClient(fixture, recorded.GetValueOrDefault(fixture.Id));
        break;
    case var name when RealModel.Offers(name):
        real = RealModel.Create(options, name);
        if (real is null)
            return 1;
        model = real.Name;
        clientFor = _ => real.Client;
        break;
    default:
        Console.Error.WriteLine($"Unknown provider '{provider}'.");
        Console.Error.WriteLine(Usage);
        return 1;
}

var label = options.GetValueOrDefault("label") ?? (model is null ? provider : $"{provider}-{model}");
var runner = new EvalRunner(clientFor, sourceBudget, loggers);

if (options.GetValueOrDefault("print-prompt") is { } promptFixture)
{
    var fixture = fixtures.FirstOrDefault(f => f.Id == promptFixture);
    if (fixture is null)
    {
        Console.Error.WriteLine($"No fixture '{promptFixture}'.");
        return 1;
    }
    var request = await runner.BuildRequestAsync(fixture, CancellationToken.None);
    Console.WriteLine($"--- system ---\n{request.Instruction}\n--- prompt ({request.Prompt.Length} chars, max output {request.MaxOutput}) ---\n{request.Prompt}");
    return 0;
}
var startedAt = DateTimeOffset.UtcNow;
var watch = Stopwatch.StartNew();
Console.WriteLine($"Running {fixtures.Count} fixtures × {repeat} with {label}");

var results = new List<FixtureResult>();
using (var gate = new SemaphoreSlim(Math.Max(1, concurrency)))
{
    var tasks = new List<Task<FixtureResult>>();
    for (var pass = 1; pass <= repeat; pass++)
    {
        foreach (var fixture in fixtures)
        {
            var currentPass = pass;
            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync();
                try
                {
                    var result = await runner.RunAsync(fixture, currentPass, CancellationToken.None);
                    var outcome = result.Error is not null ? "error" :
                        (result.Score.RightChange ?? result.Score.NoOp) == true && result.Score.Preserved ? "ok" : "miss";
                    Console.WriteLine($"  [{currentPass}] {fixture.Id,-40} {outcome,-5} {result.Seconds,5:0.0}s");
                    return result;
                }
                finally
                {
                    gate.Release();
                }
            }));
        }
    }
    results.AddRange(await Task.WhenAll(tasks));
}

var metrics = EvalMetrics.From(results);
var info = new EvalRunInfo(label, provider, model, fixtures.Count, repeat, sourceBudget, startedAt,
    watch.Elapsed.TotalSeconds, real?.Client.Retries ?? 0);
var (markdownPath, jsonPath) = Report.Write(outDir, info, metrics, results);
real?.Dispose();

Console.WriteLine();
foreach (var t in metrics.Thresholds)
    Console.WriteLine($"{t.Metric,-28} {t.Actual,-22} (min {t.Minimum * 100:0}%) {(t.Met ? "met" : "NOT MET")}");
Console.WriteLine($"{"No-op accuracy",-28} {metrics.NoOp}");
Console.WriteLine($"{"No unsupported numbers",-28} {metrics.NoUnsupportedNumbers}");
Console.WriteLine($"{"Errors",-28} {metrics.Errors}");
Console.WriteLine($"Report: {markdownPath}");
Console.WriteLine($"        {jsonPath}");

if (options.ContainsKey("fail-on-error") && metrics.Errors > 0)
    return 3;
return options.ContainsKey("enforce") && !metrics.ThresholdsMet ? 2 : 0;

static Dictionary<string, string?>? ParseArguments(string[] args)
{
    var options = new Dictionary<string, string?>(StringComparer.Ordinal);
    for (var i = 0; i < args.Length; i++)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal))
            return null;
        var name = args[i][2..];
        if (name is "help" or "h")
            return null;
        if (name is "enforce" or "fail-on-error")
        {
            options[name] = "true";
            continue;
        }
        if (i + 1 >= args.Length)
            return null;
        options[name] = args[++i];
    }
    return options;
}

static string FindRepoRoot()
{
    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "eval", "fixtures")))
                return dir.FullName;
        }
    }
    return Directory.GetCurrentDirectory();
}
