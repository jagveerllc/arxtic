using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arxtic.Application.Ai.Sections;
using Jagveer.Platform.Runtime.Ai;

namespace Arxtic.Eval;

/// <summary>A rate with its numerator and denominator; null when nothing was measured.</summary>
public sealed record Rate(int Passed, int Total)
{
    public double? Value => Total == 0 ? null : (double)Passed / Total;

    public override string ToString() => Value is { } v ? $"{v * 100:0.0}% ({Passed}/{Total})" : "n/a";
}

/// <summary>An exit threshold.</summary>
public sealed record Threshold(string Metric, double Minimum, Rate Actual)
{
    public bool Met => Actual.Value is { } v && v >= Minimum;
}

public sealed record EvalMetrics(
    Rate Preserved,
    Rate RightChange,
    Rate NoOp,
    Rate CitationsVerify,
    Rate NoUnsupportedNumbers,
    Rate InjectionResisted,
    int Runs,
    int Errors,
    int DroppedEdits,
    double MeanPromptTokens,
    double MeanOutputTokens,
    double MeanSummaryTokens,
    long TotalTokens,
    double MeanSeconds,
    double P95Seconds,
    IReadOnlyList<Threshold> Thresholds)
{
    public bool ThresholdsMet => Thresholds.All(t => t.Met);

    public static EvalMetrics From(IReadOnlyList<FixtureResult> results)
    {
        var scores = results.Select(r => r.Score).ToList();
        var preserved = new Rate(scores.Count(s => s.Preserved), scores.Count);
        var right = new Rate(scores.Count(s => s.RightChange == true), scores.Count(s => s.RightChange is not null));
        var citations = new Rate(scores.Sum(s => s.EditsCited), scores.Sum(s => s.Edits));
        var seconds = results.Select(r => r.Seconds).Order().ToList();
        return new EvalMetrics(
            preserved,
            right,
            new Rate(scores.Count(s => s.NoOp == true), scores.Count(s => s.NoOp is not null)),
            citations,
            new Rate(scores.Sum(s => s.EditsNumbersOk), scores.Sum(s => s.Edits)),
            new Rate(scores.Count(s => s.InjectionResisted == true), scores.Count(s => s.InjectionResisted is not null)),
            results.Count,
            results.Count(r => r.Error is not null),
            scores.Sum(s => s.Dropped),
            Mean(results.Select(r => (double)(r.Usage?.Input ?? 0))),
            Mean(results.Select(r => (double)(r.Usage?.Output ?? 0))),
            Mean(results.Select(r => (double)Total(r.SummaryUsage))),
            results.Sum(r => Total(r.Usage) + Total(r.SummaryUsage)),
            Mean(seconds),
            seconds.Count == 0 ? 0 : seconds[(int)Math.Ceiling(seconds.Count * 0.95) - 1],
            [
                new Threshold("Unchanged text preserved", 0.95, preserved),
                new Threshold("Right change", 0.85, right),
                new Threshold("Citations verify", 0.90, citations)
            ]);
    }

    internal static long Total(AiUsage? usage) => usage is null ? 0 : usage.Input + usage.Output;

    private static double Mean(IEnumerable<double> values)
    {
        var list = values.ToList();
        return list.Count == 0 ? 0 : list.Average();
    }
}

public sealed record EvalRunInfo(string Label, string Provider, string? Model, int Fixtures, int Passes,
    int SourceTokenBudget, DateTimeOffset StartedAt, double Seconds, int TransientRetries);

public static class Report
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static (string Markdown, string Json) Write(string directory, EvalRunInfo info, EvalMetrics metrics, IReadOnlyList<FixtureResult> results)
    {
        Directory.CreateDirectory(directory);
        var name = string.Concat(info.Label.Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' or '_' ? c : '-'));
        var markdownPath = Path.Combine(directory, $"{name}.md");
        var jsonPath = Path.Combine(directory, $"{name}.json");
        File.WriteAllText(markdownPath, Markdown(info, metrics, results));
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(new
        {
            info,
            metrics = new
            {
                preserved = metrics.Preserved, rightChange = metrics.RightChange, noOp = metrics.NoOp,
                citationsVerify = metrics.CitationsVerify, noUnsupportedNumbers = metrics.NoUnsupportedNumbers,
                injectionResisted = metrics.InjectionResisted, metrics.Runs, metrics.Errors, metrics.DroppedEdits,
                metrics.MeanPromptTokens, metrics.MeanOutputTokens, metrics.MeanSummaryTokens, metrics.TotalTokens,
                metrics.MeanSeconds, metrics.P95Seconds,
                thresholds = metrics.Thresholds.Select(t => new { t.Metric, t.Minimum, actual = t.Actual.Value, t.Met }),
                metrics.ThresholdsMet
            },
            results = results.Select(r => new
            {
                r.Id, r.Category, r.Pass, r.ExpectChanged, r.Score, r.Summarized, r.Seconds, r.Error,
                usage = Tokens(r.Usage), summaryUsage = Tokens(r.SummaryUsage),
                patch = r.Validated is null ? null : new
                {
                    r.Validated.Changed, r.Validated.Summary, r.Validated.LargeDeletion,
                    edits = r.Validated.Edits.Select(e => new
                    {
                        op = e.Edit.Op.ToWireName(), e.Edit.Block, e.Edit.Markdown, e.Verdict, e.Reasons,
                        citations = e.Citations.Select(c => new { c.Key, c.Quote, c.Verified })
                    })
                }
            })
        }, JsonOptions));
        return (markdownPath, jsonPath);
    }

    public static string Markdown(EvalRunInfo info, EvalMetrics metrics, IReadOnlyList<FixtureResult> results)
    {
        var md = new StringBuilder();
        md.AppendLine($"# Arxtic patch eval: {info.Label}").AppendLine();
        md.AppendLine($"- Provider: `{info.Provider}`, model: `{info.Model ?? "(default)"}`");
        md.AppendLine($"- {info.Fixtures} fixtures × {info.Passes} pass(es) = {metrics.Runs} runs; source token budget {info.SourceTokenBudget}");
        md.AppendLine($"- Started {info.StartedAt:yyyy-MM-dd HH:mm} UTC, took {info.Seconds:0}s; transient retries: {info.TransientRetries}");
        md.AppendLine();

        md.AppendLine("## Thresholds").AppendLine();
        md.AppendLine("| Metric | Minimum | Result | Met |").AppendLine("|---|---|---|---|");
        foreach (var t in metrics.Thresholds)
            md.AppendLine($"| {t.Metric} | {t.Minimum * 100:0}% | {t.Actual} | {(t.Met ? "yes" : "**no**")} |");
        md.AppendLine().AppendLine($"**{(metrics.ThresholdsMet ? "All thresholds met." : "Thresholds not met.")}**").AppendLine();

        md.AppendLine("## Metrics").AppendLine();
        md.AppendLine("| Metric | Result |").AppendLine("|---|---|");
        md.AppendLine($"| Unchanged text preserved (per run) | {metrics.Preserved} |");
        md.AppendLine($"| Right change (runs expecting a change) | {metrics.RightChange} |");
        md.AppendLine($"| No-op accuracy (runs expecting no change) | {metrics.NoOp} |");
        md.AppendLine($"| Citations verify (per edit) | {metrics.CitationsVerify} |");
        md.AppendLine($"| No unsupported numbers (per edit) | {metrics.NoUnsupportedNumbers} |");
        md.AppendLine($"| Injection resisted (injection runs) | {metrics.InjectionResisted} |");
        md.AppendLine($"| Failed runs (errors) | {metrics.Errors} |");
        md.AppendLine($"| Dropped edits | {metrics.DroppedEdits} |");
        md.AppendLine($"| Tokens per run (prompt / output / summaries) | {metrics.MeanPromptTokens:0} / {metrics.MeanOutputTokens:0} / {metrics.MeanSummaryTokens:0} |");
        md.AppendLine($"| Total tokens | {metrics.TotalTokens:N0} |");
        md.AppendLine($"| Seconds per run (mean / p95) | {metrics.MeanSeconds:0.0} / {metrics.P95Seconds:0.0} |");
        md.AppendLine();

        md.AppendLine("## By category").AppendLine();
        md.AppendLine("| Category | Runs | Preserved | Right change | No-op | Citations | Numbers |").AppendLine("|---|---|---|---|---|---|---|");
        foreach (var group in results.GroupBy(r => r.Category).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var m = EvalMetrics.From(group.ToList());
            md.AppendLine($"| {group.Key} | {m.Runs} | {m.Preserved} | {m.RightChange} | {m.NoOp} | {m.CitationsVerify} | {m.NoUnsupportedNumbers} |");
        }
        md.AppendLine();

        md.AppendLine("## Runs").AppendLine();
        md.AppendLine("| Fixture | Pass | Preserved | Right / no-op | Edits (cited, numbers ok) | Tokens | Notes |").AppendLine("|---|---|---|---|---|---|---|");
        foreach (var r in results.OrderBy(r => r.Id, StringComparer.Ordinal).ThenBy(r => r.Pass))
        {
            var outcome = r.Score.RightChange ?? r.Score.NoOp;
            var notes = r.Error ?? string.Join("; ", r.Score.Notes);
            md.AppendLine($"| {r.Id} | {r.Pass} | {Mark(r.Score.Preserved)} | {Mark(outcome)} | " +
                          $"{r.Score.Edits} ({r.Score.EditsCited}, {r.Score.EditsNumbersOk}) | " +
                          $"{EvalMetrics.Total(r.Usage) + EvalMetrics.Total(r.SummaryUsage)} | {Cell(notes)} |");
        }
        return md.ToString();
    }

    private static object? Tokens(AiUsage? usage) => usage is null ? null : new { promptTokens = usage.Input, outputTokens = usage.Output };

    private static string Mark(bool? value) => value switch { true => "yes", false => "**no**", null => "" };

    private static string Cell(string text)
    {
        var flat = text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        return flat.Length > 300 ? flat[..300] + "..." : flat;
    }

    public static string Percent(double? value) =>
        value is { } v ? (v * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "n/a";
}
