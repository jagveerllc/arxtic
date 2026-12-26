using Jagveer.Platform.Runtime.Ai;

namespace Arxtic.Eval;

/// <summary><c>--suite assistant</c>: runs eval/fixtures/assistant through the assistant's loop and scores it (AssistantEval).</summary>
public static class AssistantSuite
{
    public static async Task<int> RunAsync(
        Dictionary<string, string?> options, string repoRoot, string outDir, string provider, int sourceBudget,
        int concurrency, string? filter, HashSet<string>? ids)
    {
        var model = options.GetValueOrDefault("model");
        var dir = options.GetValueOrDefault("fixtures") ?? Path.Combine(repoRoot, "eval", "fixtures", "assistant");
        List<AssistantFixture> fixtures;
        try
        {
            fixtures = AssistantFixtureLoader.Load(dir)
                .Where(f => filter is null || f.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) || f.Category.Equals(filter, StringComparison.OrdinalIgnoreCase))
                .Where(f => ids is null || ids.Contains(f.Id))
                .ToList();
        }
        catch (Exception e) when (e is InvalidDataException or DirectoryNotFoundException)
        {
            Console.Error.WriteLine($"Invalid assistant fixtures: {e.Message}");
            return 1;
        }
        if (fixtures.Count == 0)
        {
            Console.Error.WriteLine($"No assistant fixtures in {dir}.");
            return 1;
        }

        RealModel? real = null;
        Func<AssistantFixture, IAiClient> clientFor;
        switch (provider)
        {
            case "stub":
                clientFor = _ => new AssistantStubAiClient();
                break;
            case "oracle":
                clientFor = fixture => new AssistantOracleAiClient(fixture);
                break;
            case var name when RealModel.Offers(name):
                real = RealModel.Create(options, name);
                if (real is null)
                    return 1;
                model = real.Name;
                clientFor = _ => real.Client;
                break;
            default:
                Console.Error.WriteLine($"The assistant suite runs with stub, oracle or a real provider, not '{provider}'.");
                return 1;
        }

        var label = options.GetValueOrDefault("label") ?? (model is null ? provider : $"{provider}-{model}");
        if (options.GetValueOrDefault("print-prompt") is { } id)
        {
            var fixture = fixtures.FirstOrDefault(f => f.Id == id);
            if (fixture is null)
            {
                Console.Error.WriteLine($"No assistant fixture '{id}'.");
                return 1;
            }
            // The first prompt, and the next after the stub's read_document step.
            var printer = new PromptPrinter();
            await AssistantEval.RunAsync(fixture, printer, sourceBudget, CancellationToken.None);
            Console.Write(printer.Prompts.Count > 1 ? printer.Prompts[1] : printer.Prompts[0]);
            return 0;
        }

        Console.WriteLine($"Running {fixtures.Count} assistant fixtures with {label}");
        var results = new List<AssistantRunResult>();
        using (var gate = new SemaphoreSlim(Math.Max(1, concurrency)))
        {
            var tasks = fixtures.Select(async fixture =>
            {
                await gate.WaitAsync();
                try
                {
                    var result = await AssistantEval.RunAsync(fixture, clientFor(fixture), sourceBudget, CancellationToken.None);
                    Console.WriteLine($"  {fixture.Id,-40} {(result.Error is not null ? "error" : result.Score.Problems.Count == 0 ? "ok" : "miss"),-5} {result.Seconds,5:0.0}s");
                    return result;
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();
            results.AddRange(await Task.WhenAll(tasks));
        }
        real?.Dispose();

        var metrics = AssistantEval.Metrics(results);
        var (markdown, json) = AssistantEval.Write(outDir, label, provider, model, metrics, results);
        Console.WriteLine();
        foreach (var t in metrics.Thresholds)
            Console.WriteLine($"{t.Metric,-28} {t.Actual,-22} (min {t.Minimum * 100:0}%) {(t.Met || t.Actual.Total == 0 ? "met" : "NOT MET")}");
        Console.WriteLine($"{"Passed",-28} {metrics.Passed}");
        Console.WriteLine($"{"Right kind of result",-28} {metrics.FinalRight}");
        Console.WriteLine($"{"Expected content",-28} {metrics.ContentRight}");
        Console.WriteLine($"{"Errors",-28} {metrics.Errors}");
        Console.WriteLine($"Report: {markdown}");
        Console.WriteLine($"        {json}");
        if (options.ContainsKey("fail-on-error") && metrics.Errors > 0)
            return 3;
        // The oracle must pass every fixture outright.
        var enforce = options.ContainsKey("enforce");
        if (enforce && provider == "oracle" && metrics.Passed.Passed < metrics.Passed.Total)
            return 2;
        return enforce && !metrics.ThresholdsMet ? 2 : 0;
    }

    /// <summary>The stub's steps, keeping each prompt (for --print-prompt).</summary>
    private sealed class PromptPrinter : IAiClient
    {
        private readonly AssistantStubAiClient _stub = new();

        public List<string> Prompts { get; } = [];

        public Task<AiAnswer> AskAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Prompts.Add(request.Prompt);
            return _stub.AskAsync(request, cancellationToken);
        }
    }
}
