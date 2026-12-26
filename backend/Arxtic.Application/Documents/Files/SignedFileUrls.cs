using System.Globalization;
using System.Text.RegularExpressions;
using Arxtic.Application.Common;
using Arxtic.Domain.Documents;
using Jagveer.Platform.Runtime;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Files;

/// <summary>The <c>Files</c> configuration section: how long signed file URLs last (CONTRACTS C22).</summary>
public sealed class FilesOptions
{
    public const string SectionName = "Files";

    /// <summary>Signed URLs the editor asks for (<c>files/sign</c>), in minutes: 1 to 1440.</summary>
    public int SignedUrlMinutes { get; set; } = 15;

    /// <summary>Signed image URLs in HTML exports, in days: 1 to 7.</summary>
    public int ExportUrlDays { get; set; } = 7;
}

public sealed class FilesOptionsValidator : IValidateOptions<FilesOptions>
{
    public ValidateOptionsResult Validate(string? name, FilesOptions options)
    {
        var failures = new List<string>();
        if (options.SignedUrlMinutes is < 1 or > 1440)
            failures.Add("Files:SignedUrlMinutes must be 1 to 1440.");
        if (options.ExportUrlDays is < 1 or > SignedFileUrls.MaxDays)
            failures.Add($"Files:ExportUrlDays must be 1 to {SignedFileUrls.MaxDays}.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>
/// File URLs that work without signing in, until they expire (CONTRACTS C22):
/// <c>/api/files/{fileId}?exp={unix seconds}&amp;sig=…</c>, signed with <c>App:SigningSecret</c>. <c>exp</c> is at most <see cref="MaxDays"/> ahead.
/// One for a member of the workspace ends in <c>&amp;member=true</c>, signed too: members' downloads have a limit of their own
/// (<see cref="FileDownloads"/>). Known limit: a signed URL works until it expires, even after the person's access changes.
/// </summary>
public sealed class SignedFileUrls(AppSecret secret, IOptions<FilesOptions> files, IOptions<AppOptions> app, TimeProvider time)
{
    public const int MaxDays = 7;

    /// <summary>The most files one sign request names.</summary>
    public const int MaxPerRequest = 200;

    /// <summary>A signed path for the editor, valid <c>Files:SignedUrlMinutes</c>.</summary>
    public string ForEditor(Guid fileId, bool member) => Path(fileId, time.GetUtcNow().AddMinutes(files.Value.SignedUrlMinutes), member);

    /// <summary>A signed absolute URL for an HTML export, valid <c>Files:ExportUrlDays</c>.</summary>
    public string ForExport(Guid fileId) => app.Value.BuildUrl(Path(fileId, time.GetUtcNow().AddDays(files.Value.ExportUrlDays)));

    public string Path(Guid fileId, DateTimeOffset expires, bool member = false)
    {
        var exp = expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $"/api/files/{fileId:D}?exp={exp}&sig={secret.Sign("files", Message(fileId, exp, member))}{(member ? "&member=true" : "")}";
    }

    /// <summary>
    /// Whether <paramref name="sig"/> signs <paramref name="fileId"/> until <paramref name="exp"/>, and that is still
    /// ahead and at most <see cref="MaxDays"/> away.
    /// </summary>
    public bool IsValid(Guid fileId, string? exp, string? sig, bool member)
    {
        if (string.IsNullOrEmpty(exp) || exp.Length > 12 || !exp.All(char.IsAsciiDigit) || !long.TryParse(exp, CultureInfo.InvariantCulture, out var seconds))
            return false;
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        if (seconds <= now || seconds > now + (long)TimeSpan.FromDays(MaxDays).TotalSeconds + 60)
            return false;
        return secret.Verify("files", Message(fileId, exp, member), sig);
    }

    private static string Message(Guid fileId, string exp, bool member) => $"{fileId:D}\n{exp}{(member ? "\nmember" : "")}";
}

/// <summary>
/// Signs the images of an HTML export (C22): the collab service writes each image's <c>src</c> from a template holding
/// a random marker, and every marked file the reader may see gets a signed URL; any other marked file gets none.
/// The marker is new for every export, so a document's text can't forge one.
/// </summary>
public sealed class ExportImageSigner
{
    private readonly string _prefix = $"https://arxtic-export.invalid/{Guid.NewGuid():N}/";

    /// <summary>The <c>fileUrl</c> template for the collab service (C7).</summary>
    public string Template => _prefix + "{id}";

    /// <summary>The file IDs the export marked.</summary>
    public IReadOnlyList<Guid> FileIds(string html) =>
        Pattern().Matches(html).Select(m => Guid.TryParse(m.Groups[1].Value, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).Distinct().ToList();

    /// <summary>Replaces each marked image with <paramref name="urlFor"/>'s URL, or nothing when it gives none.</summary>
    public string Replace(string html, Func<Guid, string?> urlFor) =>
        Pattern().Replace(html, m => Guid.TryParse(m.Groups[1].Value, out var id) ? urlFor(id) ?? string.Empty : string.Empty);

    private Regex Pattern() => new(Regex.Escape(_prefix) + "([^\"'\\s<>]*)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
}

/// <summary>Which files a reader of a document may open through it (C22).</summary>
public static class DocumentFileRules
{
    /// <summary>Workspace routes respect access to the document that owns the file, even through a different document.</summary>
    public static bool Readable(DocumentFileInfo file, Guid workspaceId, IReadOnlyCollection<Guid> hidden) =>
        file.WorkspaceId == workspaceId && (file.DocumentId is not { } owner || !hidden.Contains(owner));

    /// <summary>A document share or public render cannot grant access to a different document's files.</summary>
    public static bool InScope(DocumentFileInfo file, Document document) =>
        file.WorkspaceId == document.WorkspaceId && (file.DocumentId is null || file.DocumentId == document.Id);

    public static bool BelongsTo(DocumentFileInfo file, Document document, Projection? projection) =>
        InScope(file, document) && (file.DocumentId == document.Id || projection?.Files.Contains(file.Id) == true);
}
