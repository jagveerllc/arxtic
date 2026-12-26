using Microsoft.Extensions.Options;

namespace Arxtic.Application.Assistant;

/// <summary>The assistant's settings (<c>Assistant:*</c>, CONTRACTS C28.2). It also needs AI on (<c>Ai:Provider</c>).</summary>
public sealed class AssistantOptions
{
    public const string SectionName = "Assistant";

    /// <summary>Off hides the assistant (503 on its routes, <c>features.assistant: false</c>) even with AI on.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Tool steps in one request; then one final step without tools.</summary>
    public int MaxSteps { get; set; } = 6;

    /// <summary>Model calls in one request, repairs included.</summary>
    public int MaxModelCalls { get; set; } = 8;

    /// <summary>Prompt tokens in one request, over all its model calls (each sends the steps so far).</summary>
    public int MaxPromptTokens { get; set; } = 60_000;

    /// <summary>Requests one person may start per hour.</summary>
    public int RequestsPerHour { get; set; } = 30;

    /// <summary>The assistant's model calls per workspace per day (UTC); 0 means no cap.</summary>
    public int MaxModelCallsPerWorkspacePerDay { get; set; } = 500;

    /// <summary>Requests running at once in one API process; more wait in a short queue, or are refused (429).</summary>
    public int MaxConcurrentRuns { get; set; } = 4;

    /// <summary>The most a source, or a page of a document, adds to the prompt, in tokens (about four characters each).</summary>
    public int SourceTokenBudget { get; set; } = 6000;

    /// <summary>Output tokens per model call, thinking included (C28.2): a long draft, and what fits <see cref="MaxDuration"/>.</summary>
    public const int MaxOutputTokens = 16_384;

    /// <summary>The wall time of one request, from when it was made (C28.2).</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(120);

    /// <summary>
    /// A request still Running this long after it was made can't be running anywhere (every request ends within
    /// <see cref="MaxDuration"/>): it is marked Failed, at startup and every minute after.
    /// </summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);

    /// <summary>Runs are kept this long.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>A selection holds at most this many blocks.</summary>
    public const int MaxSelectionBlocks = 40;

    /// <summary>Sources chosen up front, read into the first prompt.</summary>
    public const int MaxChosenSources = 5;

    /// <summary>Earlier turns of a conversation included (question and answer).</summary>
    public const int MaxTurns = 3;
}

public sealed class AssistantOptionsValidator : IValidateOptions<AssistantOptions>
{
    public const int MaxStepsLimit = 20;
    public const int MaxModelCallsLimit = 40;
    public const int MinPromptTokens = 4000;
    public const int MaxPromptTokensLimit = 2_000_000;
    public const int MaxRequestsPerHour = 10_000;
    public const int MaxModelCallsPerDayLimit = 1_000_000;
    public const int MaxConcurrentRunsLimit = 64;
    public const int MinSourceTokenBudget = 500;
    public const int MaxSourceTokenBudget = 200_000;

    public ValidateOptionsResult Validate(string? name, AssistantOptions options)
    {
        var errors = new List<string>();
        if (options.MaxSteps is < 0 or > MaxStepsLimit)
            errors.Add($"Assistant:MaxSteps must be 0 to {MaxStepsLimit}, not {options.MaxSteps}.");
        if (options.MaxModelCalls is < 1 or > MaxModelCallsLimit)
            errors.Add($"Assistant:MaxModelCalls must be 1 to {MaxModelCallsLimit}, not {options.MaxModelCalls}.");
        if (options.MaxPromptTokens is < MinPromptTokens or > MaxPromptTokensLimit)
            errors.Add($"Assistant:MaxPromptTokens must be {MinPromptTokens} to {MaxPromptTokensLimit}, not {options.MaxPromptTokens}.");
        if (options.RequestsPerHour is < 1 or > MaxRequestsPerHour)
            errors.Add($"Assistant:RequestsPerHour must be 1 to {MaxRequestsPerHour}, not {options.RequestsPerHour}.");
        if (options.MaxModelCallsPerWorkspacePerDay is < 0 or > MaxModelCallsPerDayLimit)
            errors.Add($"Assistant:MaxModelCallsPerWorkspacePerDay must be 0 (no cap) to {MaxModelCallsPerDayLimit}, not {options.MaxModelCallsPerWorkspacePerDay}.");
        if (options.MaxConcurrentRuns is < 1 or > MaxConcurrentRunsLimit)
            errors.Add($"Assistant:MaxConcurrentRuns must be 1 to {MaxConcurrentRunsLimit}, not {options.MaxConcurrentRuns}.");
        if (options.SourceTokenBudget is < MinSourceTokenBudget or > MaxSourceTokenBudget)
            errors.Add($"Assistant:SourceTokenBudget must be {MinSourceTokenBudget} to {MaxSourceTokenBudget}, not {options.SourceTokenBudget}.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
