namespace Arxtic.Domain.Pipeline;

/// <summary>Why a job, or a section run, was started (CONTRACTS C11).</summary>
public enum TriggerType
{
    /// <summary>The schedule: a source's check interval, or a section's daily or weekly slot.</summary>
    Schedule,

    /// <summary>A source the section reads changed.</summary>
    SourceChange,

    /// <summary>An upstream section's content changed through an accepted or automatically applied change.</summary>
    UpstreamChange,

    /// <summary>Someone asked: Update now on a section.</summary>
    Manual,

    /// <summary>A new section's first run.</summary>
    FirstFill,

    /// <summary>A source's webhook (not used yet).</summary>
    Webhook,

    /// <summary>
    /// Someone changed what the section produces (its instruction, mode, add position or inputs); the run is charged to
    /// them. A Watch section only notes its new inputs; the others run once at their rhythm.
    /// </summary>
    SettingsChange
}
