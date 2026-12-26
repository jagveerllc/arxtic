using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Archives;

/// <summary>Whether an archive was made from a project or workspace (export) or is a zip someone uploaded (import).</summary>
public enum ArchiveKind
{
    Export,
    Import
}

/// <summary>What an export holds: one project, or every project of the workspace.</summary>
public enum ArchiveScope
{
    Project,
    Workspace
}

public enum ArchiveStatus
{
    Queued,
    Running,
    Succeeded,
    Failed
}

/// <summary>Where an archive's bytes are: chunk rows in the database, or chunk objects in the object store.</summary>
public enum ArchiveStorage
{
    Database,
    Object
}

/// <summary>
/// A zip export or import of a workspace's documents (CONTRACTS C48): who asked, for which project, how far its job
/// got, the report and, while it lasts, the zip itself (an export's result or an import's upload) in numbered chunks.
/// An archive expires <c>Archives:RetentionHours</c> after it was asked for; the expiry sweep removes it and its
/// chunks.
/// </summary>
public class Archive
{
    public const int MaxFileNameLength = 255;
    public const int MaxErrorLength = 1000;

    public Guid Id { get; private set; }
    public Guid WorkspaceId { get; private set; }

    /// <summary>The project an export was made from or an import goes into; null for a workspace export.</summary>
    public Guid? ProjectId { get; private set; }

    public ArchiveKind Kind { get; private set; }
    public ArchiveScope Scope { get; private set; }
    public ArchiveStatus Status { get; private set; }

    /// <summary>The person who asked; only they see the archive and download it.</summary>
    public Guid RequestedByUserId { get; private set; }

    /// <summary>The zip's name: the uploaded file's, or the export's download name.</summary>
    public string FileName { get; private set; } = string.Empty;

    /// <summary>Where the zip is; null while there is none (an export before it finished).</summary>
    public ArchiveStorage? Storage { get; private set; }

    public int ChunkCount { get; private set; }
    public long SizeBytes { get; private set; }

    /// <summary>Documents done so far, of <see cref="ItemsTotal"/>, while the job runs.</summary>
    public int ItemsDone { get; private set; }

    public int ItemsTotal { get; private set; }

    /// <summary>What the job did: counts, created documents and what it skipped, and why.</summary>
    public ArchiveReport? Report { get; private set; }

    public string? Error { get; private set; }

    /// <summary>The job doing the work (C11), whose progress stream the client follows.</summary>
    public Guid? JobId { get; private set; }

    public DateTime CreatedAt { get; private set; }
    public DateTime? StartedAt { get; private set; }
    public DateTime? CompletedAt { get; private set; }
    public DateTime ExpiresAt { get; private set; }

    public bool IsFinished => Status is ArchiveStatus.Succeeded or ArchiveStatus.Failed;

    private Archive() { } // For EF Core

    private Archive(Guid workspaceId, Guid? projectId, ArchiveKind kind, ArchiveScope scope, Guid requestedByUserId, string fileName, DateTime now, DateTime expiresAt)
    {
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Workspace id is required", nameof(workspaceId));
        if (requestedByUserId == Guid.Empty)
            throw new ArgumentException("Requester id is required", nameof(requestedByUserId));
        if (scope == ArchiveScope.Project && projectId is null)
            throw new ArgumentException("A project archive needs its project", nameof(projectId));
        if (expiresAt <= now)
            throw new RuleException(400, "An archive must expire after it is made");

        Id = Guid.NewGuid();
        WorkspaceId = workspaceId;
        ProjectId = scope == ArchiveScope.Project ? projectId : null;
        Kind = kind;
        Scope = scope;
        Status = ArchiveStatus.Queued;
        RequestedByUserId = requestedByUserId;
        FileName = ValidFileName(fileName);
        CreatedAt = now;
        ExpiresAt = expiresAt;
    }

    public static Archive ForExport(Guid workspaceId, Guid? projectId, Guid requestedByUserId, string fileName, DateTime now, DateTime expiresAt) =>
        new(workspaceId, projectId, ArchiveKind.Export, projectId is null ? ArchiveScope.Workspace : ArchiveScope.Project, requestedByUserId, fileName, now, expiresAt);

    public static Archive ForImport(Guid workspaceId, Guid projectId, Guid requestedByUserId, string fileName, DateTime now, DateTime expiresAt) =>
        new(workspaceId, projectId, ArchiveKind.Import, ArchiveScope.Project, requestedByUserId, fileName, now, expiresAt);

    public void AttachJob(Guid jobId) => JobId = jobId;

    /// <summary>The zip's bytes are stored, in <paramref name="chunks"/> chunks.</summary>
    public void Stored(ArchiveStorage storage, int chunks, long sizeBytes)
    {
        if (chunks < 0 || sizeBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(chunks));
        Storage = storage;
        ChunkCount = chunks;
        SizeBytes = sizeBytes;
    }

    /// <summary>The stored zip is gone (an import's upload after it ran; an export that failed after storing).</summary>
    public void Discarded()
    {
        Storage = null;
        ChunkCount = 0;
        SizeBytes = 0;
    }

    public void Start(DateTime now)
    {
        Status = ArchiveStatus.Running;
        StartedAt ??= now;
        Error = null;
    }

    public void Progress(int done, int total)
    {
        ItemsTotal = Math.Max(0, total);
        ItemsDone = Math.Clamp(done, 0, ItemsTotal);
    }

    public void Succeed(ArchiveReport report, DateTime now)
    {
        Status = ArchiveStatus.Succeeded;
        Report = report;
        Error = null;
        CompletedAt = now;
        ItemsDone = ItemsTotal;
    }

    public void Fail(string error, ArchiveReport? report, DateTime now)
    {
        Status = ArchiveStatus.Failed;
        Error = error.Length <= MaxErrorLength ? error : error[..MaxErrorLength];
        Report = report ?? Report;
        CompletedAt = now;
    }

    /// <summary>Keeps the archive at least until <paramref name="until"/> (a finished one is kept its retention from then).</summary>
    public void KeepUntil(DateTime until)
    {
        if (until > ExpiresAt)
            ExpiresAt = until;
    }

    private static string ValidFileName(string fileName)
    {
        var name = (fileName ?? string.Empty).Trim();
        if (name.Length == 0)
            name = "archive.zip";
        return name.Length <= MaxFileNameLength ? name : name[..MaxFileNameLength];
    }
}

/// <summary>
/// What an archive job did (C48.4): how many documents, files, live sections and sources it exported or created, the
/// documents an import created, and every entry it skipped with the reason. The lists are capped; the counts aren't.
/// </summary>
public sealed record ArchiveReport
{
    public const int MaxListed = 1000;

    public int Documents { get; init; }
    public int Files { get; init; }
    public int LiveSections { get; init; }
    public int Sources { get; init; }
    public int SkippedCount { get; init; }
    public IReadOnlyList<ArchiveCreatedDocument> Created { get; init; } = [];
    public IReadOnlyList<ArchiveSkip> Skipped { get; init; } = [];
}

/// <summary>A document an import created, from the archive's entry at <see cref="Path"/>.</summary>
public sealed record ArchiveCreatedDocument(string Path, Guid DocumentId, string Title);

/// <summary>Something an archive job left out: an entry's path (or a document's title) and why.</summary>
public sealed record ArchiveSkip(string Path, string Reason);

/// <summary>Archives and their stored chunks.</summary>
public interface IArchiveRepository
{
    Task AddAsync(Archive archive, CancellationToken cancellationToken = default);

    /// <summary>The archive, tracked.</summary>
    Task<Archive?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The person's archives in a workspace, newest first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<Archive>> ListByRequesterAsync(Guid workspaceId, Guid userId, int limit, CancellationToken cancellationToken = default);

    /// <summary>The workspace's archives still queued or running.</summary>
    Task<int> CountActiveAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    /// <summary>Archives whose <see cref="Archive.ExpiresAt"/> has passed, oldest first, tracked.</summary>
    Task<IReadOnlyList<Archive>> ListExpiredAsync(DateTime nowUtc, int limit, CancellationToken cancellationToken = default);

    /// <summary>Archives a deleted person asked for, or of the workspaces deleted with them (account erasure), tracked.</summary>
    Task<IReadOnlyList<Archive>> ListForErasureAsync(Guid userId, IReadOnlyCollection<Guid> workspaceIds, CancellationToken cancellationToken = default);

    /// <summary>Stores one chunk of an archive's zip at once.</summary>
    Task AddChunkAsync(Guid archiveId, int index, byte[] data, CancellationToken cancellationToken = default);

    Task<byte[]?> GetChunkAsync(Guid archiveId, int index, CancellationToken cancellationToken = default);

    /// <summary>Removes an archive's chunk rows at once.</summary>
    Task DeleteChunksAsync(Guid archiveId, CancellationToken cancellationToken = default);

    /// <summary>Removes the archive (saved with the next <see cref="SaveChangesAsync"/>).</summary>
    void Remove(Archive archive);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
