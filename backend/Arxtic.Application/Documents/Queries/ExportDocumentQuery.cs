using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Docx;
using Arxtic.Application.Documents.Embeds;
using Arxtic.Application.Documents.Files;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;
using System.Text;

namespace Arxtic.Application.Documents.Queries;

/// <summary>
/// A document exported as Markdown, HTML or DOCX by the collab service, named after its title (any member). In HTML, images
/// of the workspace get signed URLs valid <c>Files:ExportUrlDays</c> (CONTRACTS C22), so they load from a saved file; a
/// DOCX file embeds them (C24.2).
/// </summary>
public sealed record ExportDocumentQuery(string Sub, string WorkspaceSlug, Guid DocumentId, CollabFormat Format) : IRequest<ExportedDocument>;

/// <summary>The exported file: always sent as an attachment.</summary>
public sealed record ExportedDocument(byte[] Content, string ContentType, string FileName);

public sealed class ExportDocumentQueryValidator : AbstractValidator<ExportDocumentQuery>
{
    public ExportDocumentQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Format).IsInEnum();
    }
}

public sealed class ExportDocumentQueryHandler(
    IDocumentAccessResolver documentAccess,
    ICollabClient collab,
    IDocumentFileRepository files,
    SignedFileUrls signed,
    DocumentShareGrants shares,
    DocxExportImages docxImages,
    SectionEmbedResolver embeds) : IRequestHandler<ExportDocumentQuery, ExportedDocument>
{
    public async Task<ExportedDocument> Handle(ExportDocumentQuery request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.Read, cancellationToken);

        return await DocumentExports.ExportAsync(collab, document, request.Format, signed, async (ids, ct) =>
        {
            var hidden = (await shares.HiddenFromAsync(caller.Workspace.Id, caller.User.Id, caller.Role!.Value, ct)).ToHashSet();
            return (await files.ListInfoAsync(ids, ct)).Where(f => DocumentFileRules.Readable(f, caller.Workspace.Id, hidden))
                .Select(f => f.Id).ToHashSet();
        }, cancellationToken, docxImages, await embeds.ForExportAsync(caller, cancellationToken));
    }
}

public static class DocumentExports
{
    /// <summary>
    /// The document exported by the collab service, named after its title. In HTML, every image whose file
    /// <paramref name="readable"/> lets through gets a signed URL (C22); others get none. Collab refusals map to their
    /// problems.
    /// </summary>
    /// <param name="docxImages">Loads a DOCX export's images (CONTRACTS C24.2): the files the document shows that
    /// <paramref name="readable"/> lets through.</param>
    /// <param name="embeds">The document's embedded sections as the exporting caller may see them (C42.3, C42.5), or
    /// null when its projection lists none: then the export goes as before.</param>
    public static async Task<ExportedDocument> ExportAsync(
        ICollabClient collab, Document document, CollabFormat format, SignedFileUrls signed,
        Func<IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> readable, CancellationToken cancellationToken,
        DocxExportImages? docxImages = null, ExportEmbeds? embeds = null, bool guest = false)
    {
        // ---- Embedded sections (CONTRACTS C42.3): their content, and the images it shows, which the caller may see
        // through the embed even where the document's own rules (a guest's) wouldn't let them through.
        if (embeds is { Embeds.Count: > 0 })
            return await ExportWithEmbedsAsync(collab, document, format, signed, async (ids, ct) =>
            {
                var own = await readable(ids, ct);
                return ids.Where(id => own.Contains(id) || embeds.FileIds.Contains(id)).ToHashSet();
            }, embeds, docxImages, guest, cancellationToken);

        if (format == CollabFormat.Docx)
        {
            var embedded = docxImages is null
                ? new Dictionary<Guid, CollabExportImage>()
                : await docxImages.LoadAsync(document, readable, cancellationToken, guest, projection: embeds?.Projection);
            byte[] docx;
            try
            {
                docx = await collab.ExportDocxAsync(document.Id, embedded, cancellationToken);
            }
            catch (CollabRequestException refusal)
            {
                throw refusal.ToProblem();
            }
            return new ExportedDocument(docx, DocxFiles.ContentType, FileNames.Clean(document.Title, "document") + DocxFiles.Extension);
        }

        var images = format == CollabFormat.Html ? new ExportImageSigner() : null;
        CollabFile file;
        try
        {
            file = await collab.ExportAsync(document.Id, format, images?.Template, cancellationToken);
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }

        var content = file.Content;
        if (images is not null)
        {
            var html = Encoding.UTF8.GetString(content);
            var marked = images.FileIds(html);
            var allowed = marked.Count == 0 ? new HashSet<Guid>() : await readable(marked, cancellationToken);
            content = Encoding.UTF8.GetBytes(images.Replace(html, id => allowed.Contains(id) ? signed.ForExport(id) : null));
        }

        return Named(document, format, content);
    }

    /// <summary>C42.3's posted export: each embed's content (or the placeholder), with its images as the document's own.</summary>
    private static async Task<ExportedDocument> ExportWithEmbedsAsync(
        ICollabClient collab, Document document, CollabFormat format, SignedFileUrls signed,
        Func<IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> readable, ExportEmbeds embeds,
        DocxExportImages? docxImages, bool guest, CancellationToken cancellationToken)
    {
        var images = format == CollabFormat.Html ? new ExportImageSigner() : null;
        var pictures = format == CollabFormat.Docx && docxImages is not null
            ? await docxImages.LoadAsync(document, readable, cancellationToken, guest, embeds.FileIds, embeds.Projection)
            : null;
        CollabFile file;
        try
        {
            file = await collab.ExportWithEmbedsAsync(document.Id, new CollabExportRequest(format, embeds.Embeds, pictures, images?.Template), cancellationToken);
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }
        if (format == CollabFormat.Docx)
            return new ExportedDocument(file.Content, DocxFiles.ContentType, FileNames.Clean(document.Title, "document") + DocxFiles.Extension);

        var content = file.Content;
        if (images is not null)
        {
            var html = Encoding.UTF8.GetString(content);
            var marked = images.FileIds(html);
            var allowed = marked.Count == 0 ? new HashSet<Guid>() : await readable(marked, cancellationToken);
            content = Encoding.UTF8.GetBytes(images.Replace(html, id => allowed.Contains(id) ? signed.ForExport(id) : null));
        }
        return Named(document, format, content);
    }

    // The type follows the format asked for, whatever the collab service labelled it.
    private static ExportedDocument Named(Document document, CollabFormat format, byte[] content)
    {
        var (extension, contentType) = format == CollabFormat.Html
            ? (".html", "text/html; charset=utf-8")
            : (".md", "text/markdown; charset=utf-8");
        return new ExportedDocument(content, contentType, FileNames.Clean(document.Title, "document") + extension);
    }
}
