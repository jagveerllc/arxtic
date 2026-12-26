using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Archives;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Ai;

namespace Arxtic.Application.Archives;

/// <summary>Brings back an archive's live sections (CONTRACTS C48.3): which ones, their settings, and what they read.</summary>
public sealed class ArchiveSections(ILiveSectionRepository sections, AiModels models, TimeProvider time)
{
    /// <summary>
    /// The manifest's live sections of the documents being imported that the import recreates, old id to new id:
    /// all of them while the workspace's <c>live_sections</c> limit allows (ones an earlier attempt created count
    /// already), in document order; the others are reported and their content stays as plain text.
    /// </summary>
    internal async Task<Dictionary<Guid, Guid>> PlanAsync(
        Archive archive, WorkspaceCaller caller, IReadOnlyList<string> documentPaths, Dictionary<string, ManifestDocument> described,
        ReportBuilder report, CancellationToken cancellationToken)
    {
        var wanted = documentPaths
            .Where(described.ContainsKey)
            .SelectMany(path => described[path].LiveSections.Select(section => (Path: path, Section: section)))
            .GroupBy(s => s.Section.Id).Select(g => g.First())
            .ToList();
        var map = new Dictionary<Guid, Guid>();
        if (wanted.Count == 0)
            return map;
        var newIds = wanted.ToDictionary(w => w.Section.Id, w => ArchiveIds.For(archive.Id, "section:" + w.Section.Id.ToString("D")));
        var already = (await sections.ListByIdsAsync(newIds.Values.ToList(), cancellationToken)).Select(s => s.Id).ToHashSet();
        var limit = caller.Workspace.PlanAt(time).Limit(EntitlementKeys.Limits.LiveSections);
        var room = limit is { } most ? Math.Max(0, most - await sections.CountInWorkspaceAsync(caller.Workspace.Id, cancellationToken)) : int.MaxValue;
        foreach (var (path, section) in wanted)
        {
            var newId = newIds[section.Id];
            if (already.Contains(newId) || room-- > 0)
                map[section.Id] = newId;
            else
                report.Skip(path, $"The live section \"{TextCut.Prefix(section.Title, 80)}\" is plain text now: this workspace has reached its limit of {limit} live sections.");
        }
        return map;
    }

    /// <summary>
    /// Creates the live sections of one document, before its content (so a section the limit refuses after all stays
    /// plain text): ask first, the manifest's other settings, and the inputs the import can map. Returns old id to
    /// new id for the ones created.
    /// </summary>
    internal async Task<Dictionary<Guid, Guid>> CreateAsync(
        ImportContext context, string path, ManifestDocument? described, Document created, List<LiveSection> createdSections,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<Guid, Guid>();
        if (described is null || described.LiveSections.Count == 0)
            return map;
        var now = time.GetUtcNow().UtcDateTime;
        var list = new List<(ManifestLiveSection Manifest, LiveSection Section)>();
        foreach (var manifest in described.LiveSections)
        {
            if (!context.SectionIds.TryGetValue(manifest.Id, out var newId))
                continue;
            try
            {
                var section = new LiveSection(created.Id, context.Caller.Workspace.Id, manifest.Title, manifest.Instruction,
                    ArchiveManifest.Parse(manifest.Mode, LiveSectionMode.KeepCurrent), ChangesMode.AskFirst, Rhythm(manifest.Rhythm),
                    ArchiveManifest.Parse(manifest.AddPosition, AddPosition.Top), context.Caller.User.Id, now, placedAt: now, id: newId);
                if (manifest.Paused)
                    section.Pause(now);
                if (!string.IsNullOrWhiteSpace(manifest.Model))
                {
                    if (models.Find(manifest.Model) is { } model)
                        section.SetModel(model.Id, now);
                    else
                        context.Report.Skip(path, $"The live section \"{TextCut.Prefix(manifest.Title, 80)}\" uses the default AI model: this server doesn't offer the one it had.");
                }
                var inputs = SourceInputs(context, manifest);
                section.SetInputs(inputs, now);
                list.Add((manifest, section));
            }
            catch (RuleException ex)
            {
                context.Report.Skip(path, $"The live section \"{TextCut.Prefix(manifest.Title, 80)}\" is plain text now: {ex.Message}");
            }
        }
        if (list.Count == 0)
            return map;

        var workspaceEntitlements = context.Caller.Workspace.PlanAt(time);
        await sections.ExecuteLockedAsync(context.Caller.Workspace.Id, async ct =>
        {
            var count = await sections.CountInWorkspaceAsync(context.Caller.Workspace.Id, ct);
            var limit = workspaceEntitlements.Limit(EntitlementKeys.Limits.LiveSections);
            foreach (var (manifest, section) in list)
            {
                if (limit is { } most && count >= most)
                {
                    context.Report.Skip(path, $"The live section \"{TextCut.Prefix(manifest.Title, 80)}\" is plain text now: this workspace has reached its limit of {most} live sections.");
                    continue;
                }
                await sections.AddAsync(section, ct);
                createdSections.Add(section);
                map[manifest.Id] = section.Id;
                count++;
            }
            await sections.SaveChangesAsync(ct);
        }, cancellationToken);
        return map;
    }

    /// <summary>The source inputs the import can map; section inputs come once every document is in (<see cref="ConnectAsync"/>).</summary>
    private static List<SectionInputSpec> SourceInputs(ImportContext context, ManifestLiveSection manifest) =>
        manifest.Inputs
            .Where(i => string.Equals(i.Kind, "source", StringComparison.OrdinalIgnoreCase) && i.SourceId is { } id && context.SourceIds.Map.ContainsKey(id))
            .Select(i => new SectionInputSpec(SectionInputKind.Source, context.SourceIds.Map[i.SourceId!.Value], i.Enabled))
            .DistinctBy(i => i.TargetId)
            .Take(LiveSection.MaxInputs)
            .ToList();

    /// <summary>Adds the inputs between live sections the import recreated, and reports each input it couldn't map.</summary>
    internal async Task ConnectAsync(ImportContext context, CancellationToken cancellationToken)
    {
        if (context.CreatedSections.Count == 0)
            return;
        var created = context.CreatedSections.ToDictionary(s => s.Section.Id, s => s);
        var byOldId = context.SectionIds.Where(p => created.ContainsKey(p.Value)).ToDictionary(p => p.Key, p => p.Value);
        var now = time.GetUtcNow().UtcDateTime;
        var changed = false;
        foreach (var (section, described) in context.CreatedSections)
        {
            var manifest = described?.LiveSections.FirstOrDefault(s => context.SectionIds.GetValueOrDefault(s.Id) == section.Id);
            if (manifest is null)
                continue;
            var upstream = manifest.Inputs
                .Where(i => string.Equals(i.Kind, "section", StringComparison.OrdinalIgnoreCase) && i.SectionId is { } id && byOldId.ContainsKey(id))
                .Select(i => new SectionInputSpec(SectionInputKind.Section, byOldId[i.SectionId!.Value], i.Enabled))
                .Where(i => i.TargetId != section.Id)
                .DistinctBy(i => i.TargetId);
            // Inputs from other sections may be there already, when an earlier attempt stopped after this step.
            var missing = manifest.Inputs.Count - section.Inputs.Count(i => i.Kind == SectionInputKind.Source) - upstream.Count();
            if (upstream.Any())
            {
                var tracked = await sections.GetByIdAsync(section.Id, cancellationToken);
                if (tracked is not null)
                {
                    var all = tracked.Inputs.Select(i => new SectionInputSpec(i.Kind, i.Kind == SectionInputKind.Source ? i.SourceId!.Value : i.UpstreamSectionId!.Value, i.Enabled))
                        .Concat(upstream).DistinctBy(i => (i.Kind, i.TargetId)).Take(LiveSection.MaxInputs).ToList();
                    tracked.SetInputs(all, now);
                    changed = true;
                }
            }
            if (missing > 0)
                context.Report.Skip(described!.Path, missing == 1
                    ? $"The live section \"{TextCut.Prefix(manifest.Title, 80)}\" reads one input less: a source or section the import couldn't bring back."
                    : $"The live section \"{TextCut.Prefix(manifest.Title, 80)}\" reads {missing} inputs less: sources or sections the import couldn't bring back.");
        }
        if (changed)
            await sections.SaveChangesAsync(cancellationToken);
    }

    private static SectionRhythm Rhythm(ManifestRhythm? rhythm)
    {
        if (rhythm is null)
            return SectionRhythm.OnChange();
        try
        {
            return new SectionRhythm(
                ArchiveManifest.Parse(rhythm.Kind, RhythmKind.OnChange),
                TimeOnly.TryParseExact(rhythm.Time, "HH:mm", out var at) ? at : null,
                Enum.TryParse<DayOfWeek>(rhythm.Weekday, ignoreCase: true, out var day) ? day : null,
                rhythm.TimeZone);
        }
        catch (RuleException)
        {
            return SectionRhythm.OnChange();
        }
    }
}
