using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>The <c>Sources:Hooks</c> settings (docs/configuration.md, CONTRACTS C34). Hooks are off by default.</summary>
public sealed class SourceHooksOptions
{
    public const string SectionName = "Sources:Hooks";

    public const int MinBodyBytes = 64 * 1024;
    public const int MaxBodyBytesLimit = 25 * 1024 * 1024;

    /// <summary>Whether sources may have hooks, and <c>/api/hooks/s/…</c> accepts them.</summary>
    public bool Enabled { get; set; }

    /// <summary>Largest hook request body read; a larger one is 413.</summary>
    public int MaxBodyBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Hook requests per minute from one client address, counted before anything is looked up.</summary>
    public int RequestsPerMinutePerIp { get; set; } = 120;

    /// <summary>Verified requests per minute to one hook.</summary>
    public int RequestsPerMinutePerHook { get; set; } = 30;

    /// <summary>A check a hook asks for waits until this long after the source's last check.</summary>
    public int MinSecondsBetweenChecks { get; set; } = 30;

    public TimeSpan MinTimeBetweenChecks => TimeSpan.FromSeconds(MinSecondsBetweenChecks);
}

public sealed class SourceHooksOptionsValidator : IValidateOptions<SourceHooksOptions>
{
    public ValidateOptionsResult Validate(string? name, SourceHooksOptions options)
    {
        var errors = new List<string>();
        if (options.MaxBodyBytes is < SourceHooksOptions.MinBodyBytes or > SourceHooksOptions.MaxBodyBytesLimit)
            errors.Add($"Sources:Hooks:MaxBodyBytes must be between {SourceHooksOptions.MinBodyBytes} (64 KiB) and {SourceHooksOptions.MaxBodyBytesLimit} (25 MiB).");
        if (options.RequestsPerMinutePerIp is < 1 or > 100_000)
            errors.Add("Sources:Hooks:RequestsPerMinutePerIp must be between 1 and 100000.");
        if (options.RequestsPerMinutePerHook is < 1 or > 100_000)
            errors.Add("Sources:Hooks:RequestsPerMinutePerHook must be between 1 and 100000.");
        if (options.MinSecondsBetweenChecks is < 10 or > 3600)
            errors.Add("Sources:Hooks:MinSecondsBetweenChecks must be between 10 and 3600.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
