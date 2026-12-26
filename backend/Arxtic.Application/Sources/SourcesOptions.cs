using Arxtic.Domain.Sources;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources;

/// <summary>The <c>Sources</c> configuration section (docs/configuration.md).</summary>
public sealed class SourcesOptions
{
    public const string SectionName = "Sources";

    public const string DefaultUserAgent = "Mozilla/5.0 (compatible; Arxtic; +https://github.com/jagveerllc/arxtic)";

    /// <summary>The shortest check interval sources may use. A plan's <c>min_check_interval</c> may raise it.</summary>
    public CheckInterval MinCheckInterval { get; set; } = CheckInterval.Every15Minutes;

    /// <summary>Snapshots older than this are pruned, keeping each source's latest 20.</summary>
    public int SnapshotRetentionDays { get; set; } = 90;

    /// <summary>Most snapshots kept per source, however recent (at least 20).</summary>
    public int SnapshotMaxPerSource { get; set; } = 200;

    public WebPageSourceOptions WebPage { get; set; } = new();

    public PdfSourceOptions Pdf { get; set; } = new();

}

/// <summary>Where a PDF's text is extracted (<c>Sources:Pdf:Isolation</c>).</summary>
public enum PdfIsolation
{
    /// <summary>In a child process with a hard heap limit and a kill timeout (the default).</summary>
    Process,

    /// <summary>In the server process, within the parser's own measures only.</summary>
    None
}

/// <summary>
/// <c>Sources:Pdf</c>: reading uploaded and fetched PDFs (CONTRACTS C40.3 step 5). By default each PDF is read in a
/// child process that can't hold more than <see cref="MaxMemoryBytes"/> and is killed after
/// <see cref="ExtractTimeout"/>, so a crafted PDF can't exhaust the server's memory whatever the PDF library does.
/// </summary>
public sealed class PdfSourceOptions
{
    public const long MinMemoryBytes = 64L * 1024 * 1024;
    public const long MaxMemoryBytesLimit = 4L * 1024 * 1024 * 1024;

    public PdfIsolation Isolation { get; set; } = PdfIsolation.Process;

    /// <summary>The child's hard heap limit (<c>DOTNET_GCHeapHardLimit</c>): a PDF that needs more isn't read.</summary>
    public long MaxMemoryBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>Longest one PDF may take to read, the child's start included; past it the child is killed.</summary>
    public TimeSpan ExtractTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How many PDFs one process reads at once (each child may use up to <see cref="MaxMemoryBytes"/>).</summary>
    public int MaxConcurrentExtractions { get; set; } = 1;
}

public sealed class WebPageSourceOptions
{
    public const int MinBytes = 64 * 1024;
    public const int MaxBytesLimit = 32 * 1024 * 1024;

    /// <summary>The <c>User-Agent</c> web page fetches send.</summary>
    public string UserAgent { get; set; } = SourcesOptions.DefaultUserAgent;

    /// <summary>Largest page body read, in bytes; a larger page fails its check.</summary>
    public int MaxBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>Deepest element nesting read; a deeper page fails its check before its text is extracted.</summary>
    public int MaxDepth { get; set; } = 512;

    /// <summary>Most elements read; a page with more fails its check before its text is extracted.</summary>
    public int MaxElements { get; set; } = 100_000;

    /// <summary>Longest the text extraction of one page may take.</summary>
    public TimeSpan ExtractTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Most memory parsing one page may allocate before it is abandoned. Null (the default) means
    /// <see cref="EffectiveMaxParseAllocationBytes"/>: 40 times <see cref="MaxBytes"/>, at most 256 MiB.
    /// </summary>
    public long? MaxParseAllocationBytes { get; set; }

    /// <summary>
    /// The parse budget in force. Parsing allocates up to about 40 bytes per byte of dense HTML (a plain 1.7 MB page
    /// takes 57 MB; the densest synthetic pages near 2 MiB more), so the default follows <see cref="MaxBytes"/>.
    /// </summary>
    public long EffectiveMaxParseAllocationBytes => MaxParseAllocationBytes ?? Math.Min(40L * MaxBytes, MaxParseAllocationLimit);

    /// <summary>The highest default parse budget, whatever <see cref="MaxBytes"/> is.</summary>
    public const long MaxParseAllocationLimit = 256L * 1024 * 1024;

    /// <summary>How many pages one process extracts at once.</summary>
    public int MaxConcurrentExtractions { get; set; } = 1;
}

public sealed class SourcesOptionsValidator : IValidateOptions<SourcesOptions>
{
    public ValidateOptionsResult Validate(string? name, SourcesOptions options)
    {
        var errors = new List<string>();
        if (!Enum.IsDefined(options.MinCheckInterval) || options.MinCheckInterval == CheckInterval.Manual)
            errors.Add("Sources:MinCheckInterval must be Every15Minutes, Hourly, Every6Hours, Daily or Weekly.");
        if (options.SnapshotRetentionDays < 1)
            errors.Add("Sources:SnapshotRetentionDays must be 1 or more.");
        if (options.SnapshotMaxPerSource is < 20 or > 100_000)
            errors.Add("Sources:SnapshotMaxPerSource must be between 20 and 100000.");
        if (options.WebPage is null)
            return ValidateOptionsResult.Fail(errors.Append("Sources:WebPage is missing."));
        if (string.IsNullOrWhiteSpace(options.WebPage.UserAgent) || options.WebPage.UserAgent.Any(char.IsControl))
            errors.Add("Sources:WebPage:UserAgent must be a non-empty single line.");
        if (options.WebPage.MaxBytes is < WebPageSourceOptions.MinBytes or > WebPageSourceOptions.MaxBytesLimit)
            errors.Add($"Sources:WebPage:MaxBytes must be between {WebPageSourceOptions.MinBytes} and {WebPageSourceOptions.MaxBytesLimit}.");
        if (options.WebPage.MaxDepth is < 32 or > 2048)
            errors.Add("Sources:WebPage:MaxDepth must be between 32 and 2048.");
        if (options.WebPage.MaxElements is < 1000 or > 1_000_000)
            errors.Add("Sources:WebPage:MaxElements must be between 1000 and 1000000.");
        if (options.WebPage.ExtractTimeout < TimeSpan.FromSeconds(1) || options.WebPage.ExtractTimeout > TimeSpan.FromMinutes(5))
            errors.Add("Sources:WebPage:ExtractTimeout must be between 00:00:01 and 00:05:00.");
        if (options.WebPage.MaxParseAllocationBytes is < 8L * 1024 * 1024 or > 1024L * 1024 * 1024)
            errors.Add("Sources:WebPage:MaxParseAllocationBytes must be between 8388608 (8 MiB) and 1073741824 (1 GiB).");
        if (options.WebPage.MaxConcurrentExtractions is < 1 or > 64)
            errors.Add("Sources:WebPage:MaxConcurrentExtractions must be between 1 and 64.");
        if (options.Pdf is null)
            return ValidateOptionsResult.Fail(errors.Append("Sources:Pdf is missing."));
        if (!Enum.IsDefined(options.Pdf.Isolation))
            errors.Add("Sources:Pdf:Isolation must be Process or None.");
        if (options.Pdf.MaxMemoryBytes is < PdfSourceOptions.MinMemoryBytes or > PdfSourceOptions.MaxMemoryBytesLimit)
            errors.Add("Sources:Pdf:MaxMemoryBytes must be between 67108864 (64 MiB) and 4294967296 (4 GiB).");
        if (options.Pdf.ExtractTimeout < TimeSpan.FromSeconds(5) || options.Pdf.ExtractTimeout > TimeSpan.FromMinutes(10))
            errors.Add("Sources:Pdf:ExtractTimeout must be between 00:00:05 and 00:10:00.");
        if (options.Pdf.MaxConcurrentExtractions is < 1 or > 16)
            errors.Add("Sources:Pdf:MaxConcurrentExtractions must be between 1 and 16.");

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
