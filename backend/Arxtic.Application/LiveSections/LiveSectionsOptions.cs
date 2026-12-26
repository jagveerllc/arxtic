using Microsoft.Extensions.Options;

namespace Arxtic.Application.LiveSections;

/// <summary>The <c>LiveSections</c> configuration section (CONTRACTS C13). Every setting has a working default.</summary>
public sealed class LiveSectionsOptions
{
    public const string SectionName = "LiveSections";

    /// <summary>Edits of one run past this many are dropped (CONTRACTS C8 <c>TooManyEdits</c>).</summary>
    public int MaxEditsPerRun { get; set; } = 40;

    /// <summary>
    /// The share of a section's text a patch may remove before automatic mode turns the whole patch into
    /// suggestions (C8 <c>LargeDeletion</c>).
    /// </summary>
    public double AutoDeleteThreshold { get; set; } = 0.4;

    /// <summary>How long an On change section waits after its inputs change, so a burst of changes makes one run.</summary>
    public int DebounceSeconds { get; set; } = 120;

    /// <summary>Tokens each source may take in a run's prompt; larger sources are summarized.</summary>
    public int SourceTokenBudget { get; set; } = 6000;

    /// <summary>
    /// Section runs that call the model, per workspace per UTC day, counted from its usage records (failed calls
    /// included); 0 means no cap. Past it, runs wait for the next day (<c>WorkspaceModelCalls</c>).
    /// </summary>
    public int MaxModelCallsPerWorkspacePerDay { get; set; } = 500;

    public TimeSpan Debounce => TimeSpan.FromSeconds(DebounceSeconds);
}

/// <summary>Fails startup when a <c>LiveSections</c> setting is out of range.</summary>
public sealed class LiveSectionsOptionsValidator : IValidateOptions<LiveSectionsOptions>
{
    /// <summary>The collab service takes at most this many edits in one patch.</summary>
    public const int MaxEditsLimit = Documents.Collab.CollabPatchRequest.MaxEdits;
    public const int MaxDebounceSeconds = 3600;
    public const int MinSourceTokenBudget = 500;
    public const int MaxSourceTokenBudget = 200_000;
    public const int MaxModelCallsPerDayLimit = 1_000_000;

    public ValidateOptionsResult Validate(string? name, LiveSectionsOptions options)
    {
        var errors = new List<string>();
        if (options.MaxEditsPerRun is < 1 or > MaxEditsLimit)
            errors.Add($"LiveSections:MaxEditsPerRun must be 1 to {MaxEditsLimit}, not {options.MaxEditsPerRun}.");
        if (double.IsNaN(options.AutoDeleteThreshold) || options.AutoDeleteThreshold is < 0 or > 1)
            errors.Add($"LiveSections:AutoDeleteThreshold must be 0 to 1, not {options.AutoDeleteThreshold}.");
        if (options.DebounceSeconds is < 0 or > MaxDebounceSeconds)
            errors.Add($"LiveSections:DebounceSeconds must be 0 to {MaxDebounceSeconds}, not {options.DebounceSeconds}.");
        if (options.SourceTokenBudget is < MinSourceTokenBudget or > MaxSourceTokenBudget)
            errors.Add($"LiveSections:SourceTokenBudget must be {MinSourceTokenBudget} to {MaxSourceTokenBudget}, not {options.SourceTokenBudget}.");
        if (options.MaxModelCallsPerWorkspacePerDay is < 0 or > MaxModelCallsPerDayLimit)
            errors.Add($"LiveSections:MaxModelCallsPerWorkspacePerDay must be 0 (no cap) to {MaxModelCallsPerDayLimit}, not {options.MaxModelCallsPerWorkspacePerDay}.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
