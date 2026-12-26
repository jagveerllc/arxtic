using Arxtic.Application.Answers;
using Jagveer.Platform.Runtime.Ai;

namespace Arxtic.Eval;

/// <summary><c>--suite answers</c>: runs eval/fixtures/answers through Ask your workspace's retrieval and answerer and scores it (AnswersEval).</summary>
public static class AnswersSuite
{
    public static async Task<int> RunAsync(
        Dictionary<string, string?> options, string repoRoot, string outDir, string provider, int concurrency,
        string? filter, HashSet<string>? ids)
    {
        var model = options.GetValueOrDefault("model");
        var dir = options.GetValueOrDefault("fixtures") ?? Path.Combine(repoRoot, "eval", "fixtures", "answers");
        List<AnswersFixture> fixtures;
        try
        {
            fixtures = AnswersFixtureLoader.Load(dir)
                .Where(f => filter is null || f.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) || f.Category.Equals(filter, StringComparison.OrdinalIgnoreCase))
                .Where(f => ids is null || ids.Contains(f.Id))
                .ToList();
        }
        catch (Exception e) when (e is InvalidDataException or DirectoryNotFoundException)
        {
            Console.Error.WriteLine($"Invalid answers fixtures: {e.Message}");
            return 1;
        }
        if (fixtures.Count == 0)
        {
            Console.Error.WriteLine($"No answers fixtures in {dir}.");
            return 1;
        }

        RealModel? real = null;
        Func<AnswersFixture, IAiClient> clientFor;
        switch (provider)
        {
            case "stub":
                clientFor = _ => new AnswersStubAiClient();
                break;
            case "oracle":
                clientFor = fixture => new AnswersOracleAiClient(fixture);
                break;
            case var name when RealModel.Offers(name):
                real = RealModel.Create(options, name);
                if (real is null)
                    return 1;
                model = real.Name;
                clientFor = _ => real.Client;
                break;
            default:
                Console.Error.WriteLine($"The answers suite runs with stub, oracle or a real provider, not '{provider}'.");
                return 1;
        }

        var label = options.GetValueOrDefault("label") ?? (model is null ? provider : $"{provider}-{model}");
        if (options.GetValueOrDefault("print-prompt") is { } id)
        {
            var fixture = fixtures.FirstOrDefault(f => f.Id == id);
            if (fixture is null)
            {
                Console.Error.WriteLine($"No answers fixture '{id}'.");
                return 1;
            }
            var printer = new PromptPrinter();
            await AnswersEval.RunAsync(fixture, printer, CancellationToken.None);
            Console.Write(printer.Prompt ?? $"No model call: retrieval found nothing, so the answer is \"{WorkspaceAnswerer.NothingFound}\"\n");
            return 0;
        }

        Console.WriteLine($"Running {fixtures.Count} answers fixtures with {label}");
        var results = new List<AnswersRunResult>();
        using (var gate = new SemaphoreSlim(Math.Max(1, concurrency)))
        {
            var tasks = fixtures.Select(async fixture =>
            {
                await gate.WaitAsync();
                try
                {
                    var result = await AnswersEval.RunAsync(fixture, clientFor(fixture), CancellationToken.None);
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

        var metrics = AnswersEval.Metrics(results);
        var (markdown, json) = AnswersEval.Write(outDir, label, provider, model, metrics, results);
        Console.WriteLine();
        foreach (var t in metrics.Thresholds)
            Console.WriteLine($"{t.Metric,-28} {t.Actual,-22} (min {t.Minimum * 100:0}%) {(t.Met || t.Actual.Total == 0 ? "met" : "NOT MET")}");
        Console.WriteLine($"{"Passed",-28} {metrics.Passed}");
        Console.WriteLine($"{"Cites the right documents",-28} {metrics.CitedExpected}");
        Console.WriteLine($"{"Errors",-28} {metrics.Errors}");
        Console.WriteLine($"Report: {markdown}");
        Console.WriteLine($"        {json}");
        if (options.ContainsKey("fail-on-error") && metrics.Errors > 0)
            return 3;
        var enforce = options.ContainsKey("enforce");
        // The oracle must pass every fixture outright; the stub only checks retrieval (its answers are canned).
        if (enforce && provider == "oracle" && metrics.Passed.Passed < metrics.Passed.Total)
            return 2;
        if (enforce && provider == "stub")
            return metrics.Retrieved.Passed < metrics.Retrieved.Total ? 2 : 0;
        return enforce && !metrics.ThresholdsMet ? 2 : 0;
    }

    /// <summary>The stub's answer, keeping the prompt (for --print-prompt).</summary>
    private sealed class PromptPrinter : IAiClient
    {
        private readonly AnswersStubAiClient _stub = new();

        public string? Prompt { get; private set; }

        public Task<AiAnswer> AskAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Prompt ??= request.Prompt;
            return _stub.AskAsync(request, cancellationToken);
        }
    }
}
