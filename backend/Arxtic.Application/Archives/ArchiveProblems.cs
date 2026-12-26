using Arxtic.Application.Common;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Archives;

/// <summary>
/// 422 <c>invalid-archive</c> (C48.2): the upload isn't a zip, or it is one that is refused whole: an entry outside
/// the archive (an absolute path, <c>..</c>), a symbolic link, an encrypted entry, two entries with the same name, too
/// many entries, too much once unpacked, or an entry that unpacks far larger than it is stored.
/// </summary>
public sealed class InvalidArchiveException(string detail)
    : ProblemException(ProblemType, 422, "Invalid archive", detail)
{
    public const string ProblemType = "invalid-archive";
}

/// <summary>429 <c>archive-busy</c>: the workspace already has as many exports and imports queued or running as it may.</summary>
public sealed class ArchiveBusyException(int max)
    : ProblemException(ProblemType, 429, "Archives busy",
        $"This workspace already has {max} exports or imports in progress. Try again when one has finished.")
{
    public const string ProblemType = "archive-busy";
}

/// <summary>409 <c>archive-not-ready</c>: the archive has no zip to download (still running, failed, or an import).</summary>
public sealed class ArchiveNotReadyException(string detail)
    : ProblemException(ProblemType, 409, "Archive not ready", detail)
{
    public const string ProblemType = "archive-not-ready";
}
