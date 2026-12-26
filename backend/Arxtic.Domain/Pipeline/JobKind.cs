namespace Arxtic.Domain.Pipeline;

/// <summary>What a job does, and so what its <see cref="UpdateJob.TargetId"/> is (CONTRACTS C11).</summary>
public enum JobKind
{
    /// <summary>Checks a source for changes; the target is a source.</summary>
    CheckSource,

    /// <summary>Runs a live section; the target is a live section.</summary>
    RunSection,

    /// <summary>Chunks a source snapshot's text and embeds the chunks for retrieval (C43.3); the target is a snapshot.</summary>
    EmbedSnapshot,

    /// <summary>Checks a document against its project's sources, once a week (C12.3); the target is a document.</summary>
    CheckDocument,

    /// <summary>Exports a project or workspace as a zip (C48); the target is an archive. Runs in the archive lane.</summary>
    ExportArchive,

    /// <summary>Imports an uploaded zip into a project (C48); the target is an archive. Runs in the archive lane.</summary>
    ImportArchive
}

/// <summary>
/// Which worker loop claims a job: the pipeline's (source checks, section runs, embeddings, document checks) or the archive lane's, so
/// a long export or import never holds up the documents' own updates.
/// </summary>
public enum JobLane
{
    Pipeline,
    Archive
}

public static class JobLanes
{
    /// <summary>The kinds the archive lane runs; every other kind is the pipeline's.</summary>
    public static readonly IReadOnlyList<JobKind> ArchiveKinds = [JobKind.ExportArchive, JobKind.ImportArchive];
}
