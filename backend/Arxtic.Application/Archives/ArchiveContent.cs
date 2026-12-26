using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Arxtic.Application.Archives;

/// <summary>Ids an import derives from the archive (C48.2), so a retried import finds what an earlier attempt created.</summary>
public static class ArchiveIds
{
    /// <summary>A UUID (version 8) from the archive's id and <paramref name="key"/> (<c>document:&lt;path&gt;</c>, <c>section:&lt;id&gt;</c>).</summary>
    public static Guid For(Guid archiveId, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{archiveId:D}\n{key}"));
        var bytes = hash[..16];
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}

/// <summary>What an archive reference (<c>arxtic-import:&lt;n&gt;</c>) became: a document of the import, a stored image, or nothing.</summary>
public abstract record ArchiveTarget
{
    public sealed record Document(Guid Id) : ArchiveTarget;
    public sealed record Image(Guid FileId) : ArchiveTarget;
}

/// <summary>
/// Rewrites a converted file's document JSON for the workspace it goes into (C48.2): each reference placeholder
/// becomes its target (an image's file, a link to a document of the import) or goes (an image becomes a paragraph of
/// its alt text, a link its text); live sections keep their markers only when the import recreates them (mapped to
/// their new ids), otherwise their content stays as plain blocks; embeds of other documents' sections go; a document
/// mention or link to a document of the archive points at the new one, and one to a document outside it stays only
/// when <see cref="KeepDocument"/> says it is in the workspace; a person mention stays only for a member; a live value
/// becomes what it says.
/// </summary>
public sealed class ArchiveContent
{
    public const string ImportPrefix = "arxtic-import:";
    private const string DocumentPrefix = "arxtic-document:";

    public required IReadOnlyDictionary<string, ArchiveTarget> Targets { get; init; }

    /// <summary>Old live section id to new id, for the sections the import recreates.</summary>
    public required IReadOnlyDictionary<Guid, Guid> Sections { get; init; }

    /// <summary>Old document id (the manifest's) to the new document's id.</summary>
    public required IReadOnlyDictionary<Guid, Guid> Documents { get; init; }

    public required Func<Guid, bool> KeepDocument { get; init; }
    public required Func<Guid, bool> KeepUser { get; init; }

    /// <summary>Links that pointed nowhere the import could follow; their text stays.</summary>
    public int DroppedLinks { get; private set; }

    /// <summary>Images the import couldn't store or find; their alt text stays.</summary>
    public int DroppedImages { get; private set; }

    /// <summary>Live sections whose content stays as plain blocks.</summary>
    public int UnwrappedSections { get; private set; }

    public JsonNode Rewrite(JsonNode doc)
    {
        if (doc is JsonObject root)
            RewriteChildren(root);
        return doc;
    }

    private void RewriteChildren(JsonObject node)
    {
        if (node["content"] is not JsonArray content)
            return;
        var rewritten = new List<JsonNode>();
        foreach (var child in content.ToList())
        {
            content.Remove(child);
            if (child is not JsonObject element)
                continue;
            rewritten.AddRange(RewriteNode(element));
        }
        foreach (var child in rewritten)
            content.Add(child);
    }

    private IEnumerable<JsonNode> RewriteNode(JsonObject node)
    {
        var type = Str(node["type"]);
        switch (type)
        {
            case "image":
                return [Image(node)];
            case "liveSection":
                if (SectionId(node) is { } sectionId && Sections.TryGetValue(sectionId, out var newId))
                {
                    Attrs(node)["sectionId"] = newId.ToString("D");
                    RewriteChildren(node);
                    return [node];
                }
                UnwrappedSections++;
                RewriteChildren(node);
                return node["content"] is JsonArray children ? children.ToList().Select(c => { children.Remove(c); return c!; }).ToList() : [];
            case "sectionEmbed":
                return [];
            case "mention":
                return [Mention(node)];
            case "text":
                Links(node);
                return [node];
            default:
                RewriteChildren(node);
                return [node];
        }
    }

    private JsonNode Image(JsonObject node)
    {
        var attrs = Attrs(node);
        var fileId = Str(attrs["fileId"]);
        if (fileId is not null && Targets.TryGetValue(fileId, out var target) && target is ArchiveTarget.Image image)
        {
            attrs["fileId"] = image.FileId.ToString("D");
            return node;
        }
        DroppedImages++;
        var alt = Str(attrs["alt"]);
        return string.IsNullOrWhiteSpace(alt)
            ? new JsonObject { ["type"] = "paragraph" }
            : new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = alt }) };
    }

    private JsonNode Mention(JsonObject node)
    {
        var attrs = Attrs(node);
        var kind = Str(attrs["kind"]) ?? "user";
        var id = Guid.TryParse(Str(attrs["id"]), out var parsed) ? parsed : Guid.Empty;
        if (kind == "document" && id != Guid.Empty && Documents.TryGetValue(id, out var newId))
        {
            attrs["id"] = newId.ToString("D");
            return node;
        }
        if (id != Guid.Empty && (kind == "document" ? KeepDocument(id) : kind == "user" && KeepUser(id)))
            return node;
        var label = Str(attrs["label"]);
        if (kind == "value")
            return new JsonObject { ["type"] = "text", ["text"] = string.IsNullOrEmpty(label) ? " " : label };
        return new JsonObject { ["type"] = "text", ["text"] = "@" + (string.IsNullOrWhiteSpace(label) ? (kind == "document" ? "document" : "someone") : label) };
    }

    private void Links(JsonObject text)
    {
        if (text["marks"] is not JsonArray marks)
            return;
        foreach (var mark in marks.ToList())
        {
            if (mark is not JsonObject { } m || Str(m["type"]) != "link")
                continue;
            var href = Str(Attrs(m)["href"]) ?? string.Empty;
            var keep = LinkTarget(href);
            if (keep is null)
            {
                DroppedLinks++;
                marks.Remove(mark);
            }
            else
            {
                Attrs(m)["href"] = keep;
            }
        }
        if (marks.Count == 0)
            text.Remove("marks");
    }

    /// <summary>The href a link keeps, or null when the link goes.</summary>
    private string? LinkTarget(string href)
    {
        if (href.StartsWith(ImportPrefix, StringComparison.Ordinal))
            return Targets.TryGetValue(href, out var target) && target is ArchiveTarget.Document document ? DocumentPrefix + document.Id.ToString("D") : null;
        if (href.StartsWith(DocumentPrefix, StringComparison.Ordinal))
        {
            if (!Guid.TryParse(href[DocumentPrefix.Length..], out var id))
                return null;
            if (Documents.TryGetValue(id, out var newId))
                return DocumentPrefix + newId.ToString("D");
            return KeepDocument(id) ? href : null;
        }
        // Another app reference (a file, a section) means nothing in this workspace.
        return href.StartsWith("arxtic-", StringComparison.Ordinal) ? null : href;
    }

    private static Guid? SectionId(JsonObject node) =>
        Guid.TryParse(Str(Attrs(node)["sectionId"]), out var id) ? id : null;

    private static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject Attrs(JsonObject node)
    {
        if (node["attrs"] is JsonObject attrs)
            return attrs;
        var created = new JsonObject();
        node["attrs"] = created;
        return created;
    }
}
