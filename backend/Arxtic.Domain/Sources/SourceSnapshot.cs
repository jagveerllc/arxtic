using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Sources;

/// <summary>
/// One check of a source that fetched new content, or that failed. A check whose content hash matches the latest
/// succeeded snapshot records no new snapshot; it only refreshes that snapshot's validators.
/// </summary>
public class SourceSnapshot
{
    /// <summary>Longest <see cref="DiffFromPrevious"/> kept, in characters.</summary>
    public const int MaxDiffChars = 20_000;

    public const int MaxErrorChars = 2000;

    /// <summary>Most items a snapshot keeps.</summary>
    public const int MaxItems = 200;

    /// <summary>Longest item text kept, in characters.</summary>
    public const int MaxItemTextChars = 2000;

    /// <summary>Validators longer than this are dropped rather than cut, since a cut one would never match.</summary>
    public const int MaxValidatorChars = 1000;

    public Guid Id { get; private set; }
    public Guid SourceId { get; private set; }
    public DateTime FetchedAtUtc { get; private set; }
    public SourceSnapshotStatus Status { get; private set; }

    /// <summary>The normalized text (Markdown or plain text). Null for a failed check.</summary>
    public string? Text { get; private set; }

    /// <summary>Lowercase hex SHA-256 of the text's hash form. Null for a failed check.</summary>
    public string? ContentHash { get; private set; }

    /// <summary>Unified line diff from the previous succeeded snapshot, at most <see cref="MaxDiffChars"/>.</summary>
    public string? DiffFromPrevious { get; private set; }

    /// <summary>Keys of the items the source listed (feed entries, releases). Empty for sources without items.</summary>
    public IReadOnlyList<string> ItemKeys { get; private set; } = [];

    /// <summary>
    /// The items this snapshot found, in feed order (at most <see cref="MaxItems"/>, each text cut to
    /// <see cref="MaxItemTextChars"/>), so a consumer can replay them after a failure. Empty for sources without items.
    /// </summary>
    public IReadOnlyList<SourceSnapshotItem> Items { get; private set; } = [];

    /// <summary>
    /// The connector's validator for the next conditional check: the HTTP <c>ETag</c>, or a GitHub commit SHA.
    /// </summary>
    public string? ETag { get; private set; }

    /// <summary>The HTTP <c>Last-Modified</c> value, as the server sent it.</summary>
    public string? LastModified { get; private set; }

    public string? Error { get; private set; }

    private SourceSnapshot() { } // For EF Core

    private SourceSnapshot(Guid sourceId, DateTime fetchedAtUtc, SourceSnapshotStatus status)
    {
        if (sourceId == Guid.Empty)
            throw new ArgumentException("Source id is required", nameof(sourceId));

        Id = Guid.NewGuid();
        SourceId = sourceId;
        FetchedAtUtc = fetchedAtUtc;
        Status = status;
    }

    public static SourceSnapshot Succeeded(
        Guid sourceId,
        DateTime fetchedAtUtc,
        string text,
        string contentHash,
        string? diffFromPrevious,
        IReadOnlyList<string>? itemKeys,
        string? etag,
        string? lastModified,
        IReadOnlyList<SourceSnapshotItem>? items = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(contentHash))
            throw new ArgumentException("Content hash is required", nameof(contentHash));

        var snapshot = new SourceSnapshot(sourceId, fetchedAtUtc, SourceSnapshotStatus.Succeeded)
        {
            Text = text,
            ContentHash = contentHash,
            DiffFromPrevious = CapDiff(diffFromPrevious),
            ItemKeys = itemKeys?.Distinct(StringComparer.Ordinal).ToList() ?? [],
            Items = items?.Take(MaxItems).Select(Cut).ToList() ?? []
        };
        snapshot.RefreshValidators(etag, lastModified);
        return snapshot;
    }

    public static SourceSnapshot Failed(Guid sourceId, DateTime fetchedAtUtc, string error)
    {
        if (string.IsNullOrWhiteSpace(error))
            throw new RuleException(400, "Error message is required");

        return new SourceSnapshot(sourceId, fetchedAtUtc, SourceSnapshotStatus.Failed)
        {
            Error = error.Length > MaxErrorChars ? error[..MaxErrorChars] : error
        };
    }

    /// <summary>Stores the validators of a later check that found the same content.</summary>
    public void RefreshValidators(string? etag, string? lastModified)
    {
        ETag = etag is { Length: > 0 and <= MaxValidatorChars } ? etag : null;
        LastModified = lastModified is { Length: > 0 and <= MaxValidatorChars } ? lastModified : null;
    }

    /// <summary>Forgets the validators, so the next check fetches in full (after the source's settings change).</summary>
    public void ClearValidators()
    {
        ETag = null;
        LastModified = null;
    }

    private static SourceSnapshotItem Cut(SourceSnapshotItem item) =>
        item.Text is { Length: > MaxItemTextChars } text ? item with { Text = text[..MaxItemTextChars] } : item;

    private static string? CapDiff(string? diff)
    {
        if (string.IsNullOrEmpty(diff) || diff.Length <= MaxDiffChars)
            return string.IsNullOrEmpty(diff) ? null : diff;

        const string marker = "\n... diff truncated ...\n";
        var cut = diff.LastIndexOf('\n', MaxDiffChars - marker.Length);
        if (cut <= 0)
            cut = MaxDiffChars - marker.Length;
        return diff[..cut] + marker;
    }
}

/// <summary>An item a snapshot found (a feed entry, a release). <see cref="Key"/> is stable across checks.</summary>
public sealed record SourceSnapshotItem(string Key, string? Title, string? Url, DateTimeOffset? PublishedAt, string? Text);
