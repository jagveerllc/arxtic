using Microsoft.Extensions.Options;

namespace Arxtic.Application.Tools;

/// <summary>The tool layer's settings (<c>Tools:*</c>, CONTRACTS C26.2).</summary>
public sealed class ToolsOptions
{
    public const string SectionName = "Tools";

    public const int MinResultBytes = 64 * 1024;
    public const int MaxResultBytesLimit = 4 * 1024 * 1024;

    /// <summary>
    /// The most one tool result may hold, structured and text together, in UTF-8 bytes. A longer document pages; a
    /// longer list is cut and says so.
    /// </summary>
    public int MaxResultBytes { get; set; } = 256 * 1024;
}

public sealed class ToolsOptionsValidator : IValidateOptions<ToolsOptions>
{
    public ValidateOptionsResult Validate(string? name, ToolsOptions options) =>
        options.MaxResultBytes is < ToolsOptions.MinResultBytes or > ToolsOptions.MaxResultBytesLimit
            ? ValidateOptionsResult.Fail(
                $"Tools:MaxResultBytes must be from {ToolsOptions.MinResultBytes} to {ToolsOptions.MaxResultBytesLimit} (bytes).")
            : ValidateOptionsResult.Success;
}
