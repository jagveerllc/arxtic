using Microsoft.Extensions.Options;

namespace Arxtic.Application.Archives;

/// <summary>The <c>Archives</c> configuration section: zip exports and imports (CONTRACTS C48).</summary>
public sealed class ArchivesOptions
{
    public const string SectionName = "Archives";

    public const long DefaultMaxImportBytes = 100L * 1024 * 1024;
    public const long LargestMaxImportBytes = 2L * 1024 * 1024 * 1024;
    public const int LargestMaxImportDocuments = 10_000;
    public const int LargestRetentionHours = 168;
    public const int LargestMaxConcurrentJobs = 4;

    /// <summary>The largest zip an import accepts, in bytes: 1 MiB to 2 GiB (100 MiB).</summary>
    public long MaxImportBytes { get; set; } = DefaultMaxImportBytes;

    /// <summary>The most documents one import creates (1000); the rest are skipped and reported.</summary>
    public int MaxImportDocuments { get; set; } = 1000;

    /// <summary>How long an archive (an export's zip, an import's report) is kept, in hours: 1 to 168 (24).</summary>
    public int RetentionHours { get; set; } = 24;

    /// <summary>How many archive jobs one worker process runs at once, beside the pipeline's jobs: 1 to 4 (1).</summary>
    public int MaxConcurrentJobs { get; set; } = 1;
}

public sealed class ArchivesOptionsValidator : IValidateOptions<ArchivesOptions>
{
    public ValidateOptionsResult Validate(string? name, ArchivesOptions options)
    {
        var failures = new List<string>();
        if (options.MaxImportBytes is < 1024 * 1024 or > ArchivesOptions.LargestMaxImportBytes)
            failures.Add($"Archives:MaxImportBytes must be 1048576 (1 MiB) to {ArchivesOptions.LargestMaxImportBytes} (2 GiB).");
        if (options.MaxImportDocuments is < 1 or > ArchivesOptions.LargestMaxImportDocuments)
            failures.Add($"Archives:MaxImportDocuments must be 1 to {ArchivesOptions.LargestMaxImportDocuments}.");
        if (options.RetentionHours is < 1 or > ArchivesOptions.LargestRetentionHours)
            failures.Add($"Archives:RetentionHours must be 1 to {ArchivesOptions.LargestRetentionHours}.");
        if (options.MaxConcurrentJobs is < 1 or > ArchivesOptions.LargestMaxConcurrentJobs)
            failures.Add($"Archives:MaxConcurrentJobs must be 1 to {ArchivesOptions.LargestMaxConcurrentJobs}.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
