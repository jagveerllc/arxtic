using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arxtic.Application.Archives;

/// <summary>
/// <c>arxtic.json</c>, at the root of an exported zip (C48.1): what the archive holds, so an import can recreate its
/// live sections and sources. No person's id, name or email, and no source secret is in it.
/// </summary>
public sealed record ArchiveManifest
{
    public const string FileName = "arxtic.json";
    public const string FormatName = "arxtic-archive";
    public const int CurrentVersion = 1;

    /// <summary>The largest manifest an import reads.</summary>
    public const long MaxBytes = 16 * 1024 * 1024;

    public string Format { get; init; } = FormatName;
    public int Version { get; init; } = CurrentVersion;
    public DateTime ExportedAt { get; init; }
    public string? AppVersion { get; init; }

    /// <summary><c>project</c> or <c>workspace</c>.</summary>
    public string Scope { get; init; } = "project";

    public ManifestWorkspace? Workspace { get; init; }
    public IReadOnlyList<ManifestProject> Projects { get; init; } = [];
    public IReadOnlyList<ManifestSource> Sources { get; init; } = [];

    /// <summary>Documents the export left out, and why.</summary>
    public IReadOnlyList<ManifestSkip> Skipped { get; init; } = [];

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        MaxDepth = 32
    };

    /// <summary>The manifest in <paramref name="content"/>, or null when it isn't one this version reads.</summary>
    public static ArchiveManifest? TryRead(byte[] content)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<ArchiveManifest>(content, Json);
            return manifest is { Format: FormatName, Version: >= 1 } ? manifest : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A setting's value as this version knows it, else <paramref name="fallback"/>.</summary>
    internal static T Parse<T>(string? value, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : fallback;
}

public sealed record ManifestWorkspace(Guid Id, string Name, string Slug);

/// <summary>A project of the archive: its folder in the zip, and its documents.</summary>
public sealed record ManifestProject
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string Folder { get; init; } = string.Empty;
    public bool Archived { get; init; }
    public IReadOnlyList<ManifestDocument> Documents { get; init; } = [];
}

/// <summary>A document: its Markdown file's path in the zip, its brief, its files and its live sections.</summary>
public sealed record ManifestDocument
{
    public Guid Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string? Brief { get; init; }
    public bool Restricted { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
    public IReadOnlyList<ManifestFile> Files { get; init; } = [];
    public IReadOnlyList<ManifestLiveSection> LiveSections { get; init; } = [];
}

public sealed record ManifestFile(Guid Id, string Name, string ContentType, long SizeBytes, string Path);

/// <summary>A live section's settings (C14) and inputs; the content is in the document's Markdown, between its markers.</summary>
public sealed record ManifestLiveSection
{
    public Guid Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? Instruction { get; init; }
    public string Mode { get; init; } = "keepCurrent";
    public string Changes { get; init; } = "askFirst";
    public ManifestRhythm? Rhythm { get; init; }
    public string AddPosition { get; init; } = "top";
    public bool Paused { get; init; }

    /// <summary>The AI model chosen for the section (C51); null for the server's default, and in archives made before 0.17.0.</summary>
    public string? Model { get; init; }
    public IReadOnlyList<ManifestSectionInput> Inputs { get; init; } = [];
}

/// <summary><c>kind</c> <c>onChange</c>, <c>daily</c> or <c>weekly</c>; <c>time</c> as HH:mm; <c>weekday</c> as in C14.</summary>
public sealed record ManifestRhythm(string Kind, string? Time, string? Weekday, string? TimeZone);

/// <summary>An input: a source of <see cref="ArchiveManifest.Sources"/> or another live section, by its id in the archive.</summary>
public sealed record ManifestSectionInput(string Kind, Guid? SourceId, Guid? SectionId, bool Enabled = true);

/// <summary>
/// A source the archive's projects hold or its sections read: its connector and settings with every secret left out
/// (<see cref="SecretsLeftOut"/> says one was), so an import recreates it only where that is safe.
/// </summary>
public sealed record ManifestSource
{
    public Guid Id { get; init; }
    public Guid ProjectId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Connector { get; init; } = string.Empty;
    public string CheckInterval { get; init; } = "daily";
    public JsonElement? Config { get; init; }
    public bool SecretsLeftOut { get; init; }
}

public sealed record ManifestSkip(string Title, string Reason);
