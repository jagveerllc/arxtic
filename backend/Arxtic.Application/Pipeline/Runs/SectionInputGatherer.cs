using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Ai.Sections;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Sources;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;

namespace Arxtic.Application.Pipeline.Runs;

/// <summary>A source as a run read it: the input, the source, the snapshot used and what the prompt gets.</summary>
public sealed record GatheredSource(LiveSectionInput Input, Source Source, SourceSnapshot Snapshot, SourceInput Prompt);

/// <summary>An upstream section as a run read it, with a hash of its Markdown.</summary>
/// <param name="Placeholder">The upstream section only holds its placeholder: it has no content yet.</param>
public sealed record GatheredUpstream(UpstreamPromptItem Prompt, string Hash, bool Placeholder = false);

/// <summary>
/// Everything a run reads, and its <see cref="Hash"/>: the snapshot content hashes, the upstream sections' Markdown,
/// and what the section is asked to do (instruction, mode, add position). The same hash means the same answer, so a
/// run with an unchanged hash ends with no model call.
/// </summary>
public sealed record GatheredInputs(IReadOnlyList<GatheredSource> Sources, IReadOnlyList<GatheredUpstream> Upstream, string Json, string Hash)
{
    public bool IsEmpty => Sources.Count == 0 && Upstream.Count == 0;

    /// <summary>The names of the inputs whose content <paramref name="earlier"/>, an earlier run's <see cref="Json"/>, doesn't have.</summary>
    public IReadOnlyList<string> ChangedSince(string? earlier) =>
        Sources.Select(s => (s.Source.Name, Hash: s.Snapshot.ContentHash))
            .Concat(Upstream.Select(u => (Name: u.Prompt.Title, Hash: (string?)u.Hash)))
            .Where(i => i.Hash is null || earlier?.Contains(i.Hash) != true)
            .Select(i => i.Name).Distinct().ToList();
}

/// <summary>
/// Gathers a run's inputs (CONTRACTS C9): for each enabled source the latest successful snapshot, with the diff
/// since the snapshot the section last used; for each enabled upstream section its current blocks. A source the run
/// has no content for yet is checked first, and on Update now every source is checked again; a Busy check postpones
/// the run.
/// </summary>
public sealed class SectionInputGatherer(
    ISourceRepository sources,
    ISourceSnapshotRepository snapshots,
    ISourceChecker checker,
    ILiveSectionRepository sections,
    IDocumentRepository documents,
    SectionChanges changes)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<GatheredInputs> GatherAsync(
        LiveSection section, Projection projection, TriggerType trigger, CancellationToken cancellationToken)
    {
        var gathered = new List<GatheredSource>();
        foreach (var input in section.Inputs.Where(i => i.Enabled && i.Kind == SectionInputKind.Source))
        {
            var source = await sources.GetByIdAsync(input.TargetId, cancellationToken);
            if (source is null)
                continue;
            var snapshot = await snapshots.GetLatestSucceededAsync(source.Id, cancellationToken);
            if (snapshot is null || trigger == TriggerType.Manual)
                snapshot = await CheckAsync(section, source, trigger, cancellationToken) ?? snapshot;
            if (snapshot is null)
                continue;
            // What this run reads: its items (for Add new items) and the snapshot count as seen.
            await changes.SawSnapshotAsync(section, source.Id, snapshot.Id, cancellationToken);

            var key = $"s{gathered.Count + 1}";
            gathered.Add(new GatheredSource(input, source, snapshot, new SourceInput(
                key,
                source.Id,
                snapshot.Id,
                source.Name,
                source.ConnectorType.ToString(),
                SourceLinks.UrlOf(source),
                new DateTimeOffset(DateTime.SpecifyKind(snapshot.FetchedAtUtc, DateTimeKind.Utc)),
                snapshot.Text ?? string.Empty,
                await DiffSinceLastRunAsync(input, snapshot, cancellationToken),
                snapshot.ContentHash)));
        }

        var upstream = new List<GatheredUpstream>();
        foreach (var upstreamId in section.UpstreamSectionIds())
        {
            var other = await sections.GetByIdAsync(upstreamId, cancellationToken);
            if (other is null || other.Status == LiveSectionStatus.Detached)
                continue;
            var view = other.DocumentId == section.DocumentId ? projection : await documents.GetProjectionAsync(other.DocumentId, cancellationToken);
            if (view?.Section(other.Id) is null)
                continue;
            var blocks = view.BlocksOf(other.Id).ToList();
            var markdown = string.Join("\n\n", blocks.Select(b => b.Markdown));
            var placeholder = SectionLayout.OnlyPlaceholder(blocks.Select(b => new SectionBlock(b.Id, b.Type, b.Markdown, b.Text, b.Hash)).ToList(), other.Title);
            upstream.Add(new GatheredUpstream(new UpstreamPromptItem($"u{upstream.Count + 1}", other.Id, other.Title, markdown), Sha256(markdown), placeholder));
        }

        var json = JsonSerializer.Serialize(new
        {
            sources = gathered.Select(g => new { sourceId = g.Source.Id, snapshotId = g.Snapshot.Id, contentHash = g.Snapshot.ContentHash }),
            upstream = upstream.Select(u => new { sectionId = u.Prompt.SectionId, hash = u.Hash })
        }, Json);
        var hashInput = JsonSerializer.Serialize(new
        {
            mode = section.Mode.ToString(),
            instruction = section.Instruction,
            addPosition = section.AddPosition.ToString(),
            // In their order: which one counts when they disagree is part of what the run reads.
            sources = gathered.Select(g => $"{g.Source.Id}:{g.Snapshot.ContentHash}"),
            upstream = upstream.Select(u => $"{u.Prompt.SectionId}:{u.Hash}")
        }, Json);
        return new GatheredInputs(gathered, upstream, json, Sha256(hashInput));
    }

    /// <summary>
    /// Checks the source now (its first content, or Update now). The other sections that read it and haven't seen the
    /// snapshot it reports are marked (with their new items). Returns its latest successful snapshot, or null.
    /// </summary>
    private async Task<SourceSnapshot?> CheckAsync(LiveSection section, Source source, TriggerType trigger, CancellationToken cancellationToken)
    {
        var reason = trigger == TriggerType.Manual ? SourceCheckReason.Manual : SourceCheckReason.FirstFill;
        var result = await checker.CheckAsync(source.Id, reason, cancellationToken);
        switch (result.Outcome)
        {
            case SourceCheckOutcome.Busy:
                throw new JobPostponedException(CheckSourceJobHandler.Postponement(result), result.Error ?? "The source checker is busy.");
        }
        if (result.SnapshotId is { } snapshotId)
            await changes.SourceCheckedAsync(source.Id, snapshotId, cancellationToken, exceptSectionId: section.Id);
        return await snapshots.GetLatestSucceededAsync(source.Id, cancellationToken);
    }

    /// <summary>
    /// What changed since the snapshot the section last used: a diff against it while it is kept, else the newest
    /// snapshot's own diff. Nothing on a section's first run, which reads the whole text.
    /// </summary>
    private async Task<string?> DiffSinceLastRunAsync(LiveSectionInput input, SourceSnapshot current, CancellationToken cancellationToken)
    {
        if (input.LastSnapshotId is not { } last || last == current.Id)
            return null;
        if (await snapshots.GetByIdAsync(last, cancellationToken) is { Text: { } before } && current.Text is { } after)
            return UnifiedDiff.Create(before, after, SourceSnapshot.MaxDiffChars);
        return current.DiffFromPrevious;
    }

    internal static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

/// <summary>The link a citation of a source shows: its page, feed or repository, when it has an http(s) one.</summary>
public static class SourceLinks
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static string? UrlOf(Source source)
    {
        if (string.IsNullOrWhiteSpace(source.ConnectionConfig))
            return null;
        try
        {
            var config = JsonSerializer.Deserialize<Config>(source.ConnectionConfig, Json);
            var url = source.ConnectorType switch
            {
                ConnectorType.WebPage or ConnectorType.Api => config?.Url,
                ConnectorType.Rss => config?.FeedUrl,
                ConnectorType.GitHub when !string.IsNullOrWhiteSpace(config?.Owner) && !string.IsNullOrWhiteSpace(config.Repo) =>
                    $"https://github.com/{Uri.EscapeDataString(config.Owner.Trim())}/{Uri.EscapeDataString(config.Repo.Trim())}",
                _ => null
            };
            return Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? uri.AbsoluteUri
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Config(string? Url, string? FeedUrl, string? Owner, string? Repo);
}
