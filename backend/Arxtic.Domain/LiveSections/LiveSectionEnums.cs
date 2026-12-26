namespace Arxtic.Domain.LiveSections;

/// <summary>What a live section does when its inputs change.</summary>
public enum LiveSectionMode
{
    /// <summary>The section stays true to its sources: the model returns a patch against its blocks.</summary>
    KeepCurrent,

    /// <summary>New source items (feed entries, releases) are added; existing entries are kept.</summary>
    AddItems,

    /// <summary>Arxtic never edits: the section is marked stale when its inputs change.</summary>
    Watch
}

/// <summary>Whether a section's changes wait for a person or are applied at once.</summary>
public enum ChangesMode
{
    /// <summary>Changes become suggestions that wait for a person (the default).</summary>
    AskFirst,

    /// <summary>Changes are applied directly, between versions, unless a guardrail turns them into suggestions.</summary>
    ApplyAutomatically
}

/// <summary>Where Add new items puts new entries.</summary>
public enum AddPosition
{
    Top,
    Bottom
}

/// <summary>Whether a section is maintained (C12 <c>status</c>).</summary>
public enum LiveSectionStatus
{
    Active,

    /// <summary>Someone paused it: no scheduled runs, though Update now still works.</summary>
    Paused,

    /// <summary>Its node is no longer in the document (someone deleted it). Undo brings it back.</summary>
    Detached
}

/// <summary>What a section's header shows (C12 <c>state</c>), most pressing first.</summary>
public enum LiveSectionState
{
    Running,

    /// <summary>Its last run failed for good.</summary>
    Failing,

    /// <summary>A suggested update waits for a person.</summary>
    ChangesWaiting,

    /// <summary>A Watch section's inputs changed since it was last brought up to date.</summary>
    Stale,

    /// <summary>
    /// Nobody can say whether it is current: a source it reads was deleted or can't be read, or it has none.
    /// </summary>
    CannotCheck,

    /// <summary>It only holds its placeholder.</summary>
    NotFilled,

    /// <summary>Something it reads changed, and its next run hasn't come yet.</summary>
    UpdateDue,

    /// <summary>A section it reads, directly or through another, has a suggested update that waits for a person.</summary>
    WaitingOnInput,

    /// <summary>Someone rejected its last update, and its source still says the same.</summary>
    KeptAsWritten,

    /// <summary>Everything it reads was read and agrees with it.</summary>
    UpToDate
}

/// <summary>What a section reads.</summary>
public enum SectionInputKind
{
    Source,

    /// <summary>Another live section of the workspace (an upstream section).</summary>
    Section
}

/// <summary>Where an Add new items entry is: waiting to be written, written, or passed over.</summary>
public enum SectionItemState
{
    /// <summary>A check found it; the next run writes it.</summary>
    Pending,

    /// <summary>A run wrote it into the section (as a suggestion, or directly).</summary>
    Added,

    /// <summary>Known but never written: older entries on a first fill, or beyond a run's limit.</summary>
    Skipped
}
