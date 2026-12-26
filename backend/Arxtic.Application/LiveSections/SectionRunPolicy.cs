using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;

namespace Arxtic.Application.LiveSections;

/// <summary>When a section runs, and whether a run needs the model.</summary>
public static class SectionRunPolicy
{
    /// <summary>A section the editor inserts itself gets this long for its node to arrive before its first fill.</summary>
    public static readonly TimeSpan ClientInsertDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether a run calls the model: Keep current always; Add new items only with an instruction (otherwise the
    /// built-in format writes the entries); Watch only when someone asks for a suggested update (Update now). A Watch
    /// section's settings change only resets what it compares against.
    /// </summary>
    public static bool NeedsModel(LiveSection section, TriggerType trigger) => section.Mode switch
    {
        LiveSectionMode.KeepCurrent => true,
        LiveSectionMode.AddItems => !string.IsNullOrWhiteSpace(section.Instruction),
        LiveSectionMode.Watch => trigger == TriggerType.Manual,
        _ => true
    };

    /// <summary>
    /// The trigger a due run is queued with: an Update now and a settings change keep theirs (and their requester);
    /// otherwise On change sections run for the change, and Daily and Weekly ones on their schedule. A pending change
    /// never becomes Manual unless someone pressed Update now.
    /// </summary>
    public static TriggerType DueTrigger(LiveSection section) => section.InputsChangedBy switch
    {
        TriggerType.Manual => TriggerType.Manual,
        TriggerType.SettingsChange => TriggerType.SettingsChange,
        var reason when section.RhythmKind == RhythmKind.OnChange => reason ?? TriggerType.SourceChange,
        _ => TriggerType.Schedule
    };
}
