using System.Diagnostics;
using Arxtic.Application.Common;
using Arxtic.Application.Connectors;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources;

/// <summary>
/// <see cref="ISourceChecker"/>: one fetch per check, conditional when the last snapshot has validators. Content
/// whose hash matches the latest succeeded snapshot is Unchanged and stores nothing new (that snapshot's validators
/// are refreshed); new content becomes a snapshot with a diff from the previous one; a failure becomes a Failed
/// snapshot. Every check reschedules the source, except a Busy one, which changes nothing.
/// </summary>
public sealed class SourceChecker : ISourceChecker
{
    /// <summary>
    /// Longest one source may take to fetch (see <see cref="SourceFetch"/>): room for a GitHub repository's files.
    /// </summary>
    public static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Longest text a snapshot keeps, in characters; longer content is cut with a marker.</summary>
    public const int MaxTextChars = 600_000;

    /// <summary>The longest a provider's <c>Retry-After</c> may postpone a check (CONTRACTS C31.3); longer fails it.</summary>
    public static readonly TimeSpan MaxBusyDelay = TimeSpan.FromMinutes(15);

    private readonly ISourceRepository _sources;
    private readonly ISourceSnapshotRepository _snapshots;
    private readonly IConnectorFactory _connectors;
    private readonly IProjectRepository _projects;
    private readonly IWorkspaceRepository _workspaces;
    private readonly ISourceReadabilityListener _readability;
    private readonly SourcesOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<SourceChecker> _logger;

    public SourceChecker(
        ISourceRepository sources,
        ISourceSnapshotRepository snapshots,
        IConnectorFactory connectors,
        IProjectRepository projects,
        IWorkspaceRepository workspaces,
        ISourceReadabilityListener readability,
        IOptions<SourcesOptions> options,
        TimeProvider time,
        ILogger<SourceChecker> logger)
    {
        _sources = sources;
        _snapshots = snapshots;
        _connectors = connectors;
        _projects = projects;
        _workspaces = workspaces;
        _readability = readability;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<SourceCheckResult> CheckAsync(Guid sourceId, SourceCheckReason reason, CancellationToken ct = default)
    {
        var source = await _sources.GetByIdAsync(sourceId, ct);
        if (source is null)
            return Failed(sourceId, "Source not found.");

        var started = Stopwatch.GetTimestamp();
        var unreadable = source.IsUnreadable;
        var result = await CheckAsync(source, reason, ct);
        if (source.IsUnreadable != unreadable)
            await _readability.ReadabilityChangedAsync(source, ct);
        var tags = new TagList
        {
            { "arxtic.connector", ArxticTelemetry.Tag(source.ConnectorType) },
            { "arxtic.check.reason", ArxticTelemetry.Tag(reason) },
            { "arxtic.check.outcome", ArxticTelemetry.Tag(result.Outcome) },
        };
        ArxticTelemetry.SourceChecks.Add(1, tags);
        ArxticTelemetry.SourceCheckDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        return result;
    }

    private async Task<SourceCheckResult> CheckAsync(Source source, SourceCheckReason reason, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var previous = await _snapshots.GetLatestSucceededAsync(source.Id, ct);
        var config = source.ConnectionConfig;

        ConnectorFetch? fetch = null;
        var error = "";
        try
        {
            // A hook reported a change: this check comes from it, or one arrived since the last fetch (HookPendingAt).
            var hinted = reason == SourceCheckReason.Webhook
                         || (source.HookPendingAt is { } pending && (source.LastFetchedAtUtc is not { } fetched || pending > fetched));
            var validators = previous is null ? null : new ConnectorValidators(previous.ETag, previous.LastModified, hinted);
            var read = await SourceFetch.FetchAsync(
                _connectors.GetConnector(source.ConnectorType),
                source,
                validators is { IsEmpty: false } ? validators : null,
                FetchTimeout,
                ct);

            fetch = read.NotModified && previous is null
                ? throw new SourceReadException("The source answered \"not modified\" to a request without validators.")
                : read;
        }
        catch (SourceBusyException busy) when (busy.RetryAfter is not { } wait || wait <= MaxBusyDelay)
        {
            // Not the source's fault: record nothing, leave its health and schedule alone.
            _logger.LogInformation("Checking source {SourceId} ({Reason}) is postponed: {Message}", source.Id, reason, busy.Message);
            return new SourceCheckResult(source.Id, null, SourceCheckOutcome.Busy, null, [], busy.Message, busy.RetryAfter);
        }
        catch (SourceBusyException busy)
        {
            // A provider asking for a longer wait than a postponement allows: a failed check, retried on schedule.
            var until = _time.GetUtcNow() + busy.RetryAfter!.Value;
            error = $"Rate-limited by {busy.Provider ?? "the provider"} until {until.UtcDateTime:yyyy-MM-dd HH:mm} UTC.";
            _logger.LogWarning("Checking source {SourceId} ({Reason}) failed: {Error}", source.Id, reason, error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            error = Describe(ex);
            _logger.LogWarning(ex, "Checking source {SourceId} ({Reason}) failed: {Error}", source.Id, reason, error);
        }

        // The fetch may have taken minutes. What was read with other settings than the source has now says nothing about it.
        if (!await _sources.ReloadAsync(source, ct))
            return Failed(source.Id, "Source not found.");
        if (source.ConnectionConfig != config)
        {
            _logger.LogInformation("Source {SourceId} was edited while it was read, so it is read again", source.Id);
            return new SourceCheckResult(source.Id, null, SourceCheckOutcome.Busy, null, [], "The source's settings were changed while it was read.");
        }
        var nextCheckIn = await NextCheckInAsync(source, ct);

        if (fetch is null)
        {
            await _snapshots.AddAsync(SourceSnapshot.Failed(source.Id, now, error), ct);
            source.RecordCheck(now, error, changed: false, nextCheckIn);
            await SaveAsync(ct);
            return Failed(source.Id, error);
        }

        if (fetch.NotModified)
            return await UnchangedAsync(source, previous!, fetch.ETag ?? previous!.ETag, fetch.LastModified ?? previous!.LastModified, now, nextCheckIn, fetch.Openly, reason, ct);

        var text = SourceText.Clean(fetch.Text);
        if (text.Length > MaxTextChars)
            text = text[..MaxTextChars] + "\n\n[... truncated ...]";
        var hash = SourceText.Hash(text);

        if (previous is not null && previous.ContentHash == hash)
            return await UnchangedAsync(source, previous, fetch.ETag, fetch.LastModified, now, nextCheckIn, fetch.Openly, reason, ct);

        // A web page whose only differences are relative times or emphasis keeps its snapshot (C10): those changes
        // would otherwise mark every section reading it stale and spend a model run on nothing.
        if (source.ConnectorType == ConnectorType.WebPage && previous?.Text is { } previousText && fetch.Items is not { Count: > 0 }
            && SourceText.SameExceptNoise(previousText, text))
            return await UnchangedAsync(source, previous, fetch.ETag, fetch.LastModified, now, nextCheckIn, fetch.Openly, reason, ct);

        var diff = previous?.Text is { } before ? UnifiedDiff.Create(before, text, SourceSnapshot.MaxDiffChars) : null;
        var snapshot = SourceSnapshot.Succeeded(
            source.Id, now, text, hash, diff, fetch.Items?.Select(i => i.Key).ToList(), fetch.ETag, fetch.LastModified,
            fetch.Items?.Select(i => new SourceSnapshotItem(i.Key, i.Title, i.Url, i.PublishedAt, i.Text)).ToList());
        var known = previous?.ItemKeys.ToHashSet(StringComparer.Ordinal) ?? [];
        var newItems = fetch.Items?.Where(i => !known.Contains(i.Key)).DistinctBy(i => i.Key).ToList() ?? [];

        await _snapshots.AddAsync(snapshot, ct);
        source.RecordCheck(now, error: null, changed: true, nextCheckIn, fetch.Openly);
        await SaveAsync(ct);

        _logger.LogInformation(
            "Source {SourceId} changed ({Reason}): snapshot {SnapshotId}, {NewItems} new items",
            source.Id, reason, snapshot.Id, newItems.Count);
        return new SourceCheckResult(source.Id, snapshot.Id, SourceCheckOutcome.Changed, hash, newItems, null);
    }

    private async Task<SourceCheckResult> UnchangedAsync(
        Source source, SourceSnapshot current, string? etag, string? lastModified, DateTime now, TimeSpan? nextCheckIn, bool openly,
        SourceCheckReason reason, CancellationToken ct)
    {
        current.RefreshValidators(etag, lastModified);
        source.RecordCheck(now, error: null, changed: false, nextCheckIn, openly);
        await SaveAsync(ct);

        _logger.LogDebug("Source {SourceId} unchanged ({Reason})", source.Id, reason);
        return new SourceCheckResult(source.Id, current.Id, SourceCheckOutcome.Unchanged, current.ContentHash, [], null);
    }

    // Sources and snapshots live in one DbContext, so one save stores both.
    private Task SaveAsync(CancellationToken ct) => _sources.SaveChangesAsync(ct);

    /// <summary>The source's interval, raised to the floor in force for its workspace; null for a manual interval.</summary>
    private async Task<TimeSpan?> NextCheckInAsync(Source source, CancellationToken ct)
    {
        if (source.CheckInterval == CheckInterval.Manual)
            return null;

        WorkspaceEntitlements? entitlements = null;
        var project = await _projects.GetByIdAsync(source.ProjectId, ct);
        if (project is not null && await _workspaces.GetByIdAsync(project.WorkspaceId, ct) is { } workspace)
            entitlements = workspace.PlanAt(_time);

        return CheckIntervalFloor.For(_options, entitlements).Apply(source.CheckInterval).Duration();
    }

    private static SourceCheckResult Failed(Guid sourceId, string error) =>
        new(sourceId, null, SourceCheckOutcome.Failed, null, [], error);

    /// <summary>What failed, for people. Anything that wasn't written for them says only that.</summary>
    internal static string Describe(Exception ex) =>
        ex is ProblemException or OutboundException ? ex.Message : "The source couldn't be read.";
}
