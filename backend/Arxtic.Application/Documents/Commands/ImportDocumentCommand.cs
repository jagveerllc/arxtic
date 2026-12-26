using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Authorization;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Docx;
using Arxtic.Application.Documents.Files;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Runtime.Storage;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Commands;

/// <summary>
/// Creates a document from a Markdown, HTML or Word file (any role that may edit content). The collab service converts the
/// file first (<c>/internal/import</c>), so a file it can't use (422 <c>invalid-content</c>) creates nothing; then
/// the document is created from the converted content with an Import version, and titled after the file.
/// Refused with 413 <c>file-too-large</c> over <see cref="MaxBytes"/> (CONTRACTS C7; for DOCX,
/// <c>Documents:MaxDocxImportBytes</c>) and 415 <c>unsupported-file-type</c> for anything but Markdown (<c>.md</c>,
/// <c>.markdown</c>, <c>.txt</c>), HTML (<c>.html</c>, <c>.htm</c>) and Word (<c>.docx</c>, recognized by its bytes).
/// A Word file's images are stored as files of the new document (C24.1), and the view carries <c>warnings</c> for what
/// was left out.
/// </summary>
public sealed record ImportDocumentCommand(
    string Sub,
    string WorkspaceSlug,
    Guid ProjectId,
    string? FileName,
    string? ClaimedContentType,
    byte[] Content) : IRequest<DocumentView>
{
    /// <summary>
    /// 2 MiB for Markdown and HTML: the collab service converts imports off its event loop, within a time limit. Word files
    /// have their own cap, <c>Documents:MaxDocxImportBytes</c>.
    /// </summary>
    public const long MaxBytes = 2 * 1024 * 1024;

    public static readonly IReadOnlyList<string> AllowedTypes = ["text/markdown", "text/html", DocxFiles.ContentType];
}

public sealed class ImportDocumentCommandValidator : AbstractValidator<ImportDocumentCommand>
{
    public ImportDocumentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.ProjectId).NotEmpty().WithMessage("Project id is required");
        RuleFor(x => x.Content).NotEmpty().WithMessage("The file is empty.");
    }
}

public sealed class ImportDocumentCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    ICollabClient collab,
    DocumentCreator creator,
    DocumentViewBuilder views,
    IDocumentFileRepository files,
    FileStore store,
    WorkspaceStorage storage,
    IOptions<DocumentsOptions> documentsOptions,
    IOptions<StorageOptions> storageOptions,
    ILogger<ImportDocumentCommandHandler> logger) : IRequestHandler<ImportDocumentCommand, DocumentView>
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public async Task<DocumentView> Handle(ImportDocumentCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.EditContent, cancellationToken);
        var project = await creator.RequireProjectAsync(caller, request.ProjectId, cancellationToken);

        var fileName = FileNames.Clean(request.FileName, "Imported document");
        var format = FormatOf(fileName, request.ClaimedContentType, request.Content)
                     ?? throw new UnsupportedFileTypeException(
                         "Only Markdown (.md), HTML (.html) and Word (.docx) files can be imported.", ImportDocumentCommand.AllowedTypes);
        if (format == CollabFormat.Docx)
            return await ImportDocxAsync(caller, project, fileName, request.Content, cancellationToken);

        if (request.Content.LongLength > ImportDocumentCommand.MaxBytes)
            throw new FileTooLargeException(ImportDocumentCommand.MaxBytes, "An imported file");
        var text = Decode(request.Content);

        System.Text.Json.JsonElement json;
        try
        {
            json = await collab.ImportAsync(format, text, cancellationToken);
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }

        var document = await creator.CreateAsync(
            caller, project, TitleFrom(fileName), CollabContent.FromJson(json), CollabCreateReason.Import, cancellationToken);
        return await views.ViewAsync(document, DocumentAccess.EditorLevel(document), cancellationToken);
    }

    /// <summary>
    /// A Word file (CONTRACTS C24.1): converted by the collab service, then the document is created with its images stored
    /// as files of it (the upload rules: an image type by its bytes, at most <c>Storage:MaxFileBytes</c>) and the
    /// references in the content replaced by their file IDs. Images that can't be stored are left out, with a warning.
    /// </summary>
    private async Task<DocumentView> ImportDocxAsync(
        WorkspaceCaller caller, Domain.Projects.Project project, string fileName, byte[] content, CancellationToken cancellationToken)
    {
        var max = documentsOptions.Value.MaxDocxImportBytes;
        if (content.LongLength > max)
            throw new FileTooLargeException(max, "An imported Word file");
        if (!DocxFiles.IsWordDocument(content))
            throw new UnsupportedFileTypeException("That file isn't a Word document (.docx).", ImportDocumentCommand.AllowedTypes);

        CollabDocxImport converted;
        try
        {
            converted = await collab.ImportDocxAsync(content, cancellationToken);
        }
        catch (CollabRequestException refusal) when (refusal.Kind == CollabErrorKind.TooLargeToConvert && !string.IsNullOrWhiteSpace(refusal.Detail))
        {
            // A Word file has several caps (its parts, their size, images, blocks): say which one it hit.
            var reason = TextCut.Prefix(refusal.Detail.Trim(), CollabRejectedException.MaxReasonLength);
            throw new CollabRejectedException(CollabRejectedException.TooLargeToConvert, "Too large to convert", 413,
                $"The Word file is too big to convert. {reason}")
            {
                Extensions = refusal.Max is { } limit ? new Dictionary<string, object?> { ["max"] = limit } : new Dictionary<string, object?>()
            };
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }

        var warnings = converted.Warnings.ToList();
        var images = DocxFiles.StorableImages(converted.Images, storageOptions.Value.MaxFileBytes, warnings);
        if (images.Count > 0 && !await storage.FitsAsync(caller.Workspace, images.Sum(i => i.Image.Data.LongLength), cancellationToken))
        {
            warnings.Add($"The {(images.Count == 1 ? "image was" : $"{images.Count} images were")} left out: this workspace has used its file storage.");
            images = [];
        }
        var document = await creator.CreateAsync(caller, project, TitleFrom(fileName), async (created, ct) =>
        {
            var fileIds = new Dictionary<string, Guid>();
            foreach (var (image, contentType) in images)
            {
                var file = new DocumentFile(
                    caller.Workspace.Id, created.Id, DocxFiles.ImageName(image, contentType), contentType, image.Data.LongLength, caller.User.Id);
                await store.StoreAsync(file, image.Data, ct);
                await files.AddAsync(file, ct);
                fileIds[image.Ref] = file.Id;
            }
            if (fileIds.Count > 0)
                await files.SaveChangesAsync(ct);
            var json = JsonNode.Parse(converted.Json.GetRawText(), documentOptions: new JsonDocumentOptions { MaxDepth = 1024 })!;
            var rewritten = DocxFiles.WithFileIds(json, fileIds);
            using var parsed = JsonDocument.Parse(rewritten.ToJsonString(), new JsonDocumentOptions { MaxDepth = 1024 });
            return CollabContent.FromJson(parsed.RootElement.Clone());
        }, CollabCreateReason.Import, templateKey: null, cancellationToken);

        logger.LogInformation("Imported a Word file as document {DocumentId} with {Images} images and {Warnings} warnings",
            document.Id, images.Count, warnings.Count);
        var view = await views.ViewAsync(document, DocumentAccess.EditorLevel(document), cancellationToken);
        return view with { Warnings = warnings.Take(20).ToList() };
    }

    /// <summary>
    /// By the extension; only a file without one goes by the claimed type, and then a ZIP is taken for a Word file (which
    /// <see cref="DocxFiles.IsWordDocument"/> then confirms).
    /// </summary>
    public static CollabFormat? FormatOf(string fileName, string? claimedType, byte[]? content = null)
    {
        switch (Path.GetExtension(fileName).ToLowerInvariant())
        {
            case ".md" or ".markdown" or ".txt":
                return CollabFormat.Markdown;
            case ".html" or ".htm":
                return CollabFormat.Html;
            case DocxFiles.Extension:
                return CollabFormat.Docx;
            case not "":
                return null;
        }
        return claimedType?.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "text/markdown" or "text/x-markdown" or "text/plain" => CollabFormat.Markdown,
            "text/html" => CollabFormat.Html,
            DocxFiles.ContentType => CollabFormat.Docx,
            _ when content is [0x50, 0x4B, 3, 4, ..] => CollabFormat.Docx,
            _ => null
        };
    }

    /// <summary>The file name without its extension, as a document title.</summary>
    public static string TitleFrom(string fileName)
    {
        var title = Path.GetFileNameWithoutExtension(fileName).Trim();
        if (title.Length == 0)
            return "Imported document";
        return TextCut.Prefix(title, Document.MaxTitleLength).TrimEnd();
    }

    /// <summary>UTF-8, with or without a byte order mark; anything else is 422 <c>invalid-content</c>.</summary>
    private static string Decode(byte[] content)
    {
        try
        {
            var text = StrictUtf8.GetString(content);
            return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
        }
        catch (DecoderFallbackException)
        {
            throw new CollabRejectedException(
                CollabRejectedException.InvalidContent, "Content rejected", 422, "The file isn't UTF-8 text.");
        }
    }
}
