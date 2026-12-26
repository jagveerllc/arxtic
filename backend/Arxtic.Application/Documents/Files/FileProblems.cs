using Arxtic.Application.Common;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Documents.Files;

/// <summary>413 <c>file-too-large</c>: an upload or import over its cap. <c>max</c> is the cap in bytes.</summary>
public sealed class FileTooLargeException : ProblemException
{
    public const string ProblemType = "file-too-large";

    public FileTooLargeException(long maxBytes, string what = "The file")
        : base(ProblemType, 413, "File too large", $"{what} is larger than the limit of {FormatSize(maxBytes)}.")
    {
        Extensions = new Dictionary<string, object?> { ["max"] = maxBytes };
    }

    private static string FormatSize(long bytes) =>
        bytes % (1024 * 1024) == 0 ? $"{bytes / (1024 * 1024)} MiB" : bytes % 1024 == 0 ? $"{bytes / 1024} KiB" : $"{bytes} bytes";
}

/// <summary>415 <c>unsupported-file-type</c>: not a type this upload accepts. <c>allowed</c> lists them.</summary>
public sealed class UnsupportedFileTypeException : ProblemException
{
    public const string ProblemType = "unsupported-file-type";

    public UnsupportedFileTypeException(string detail, IReadOnlyList<string> allowed)
        : base(ProblemType, 415, "Unsupported file type", detail)
    {
        Extensions = new Dictionary<string, object?> { ["allowed"] = allowed };
    }
}
