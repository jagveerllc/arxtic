using System.IO.Compression;
using System.Text.Json.Nodes;
using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Domain.Archives;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Projects;

namespace Arxtic.Application.Archives;

/// <summary>Old source id to the source the import uses, and how many it created.</summary>
internal sealed class SourceMap
{
    public Dictionary<Guid, Guid> Map { get; } = [];
    public int Created { get; set; }
}

/// <summary>What one import knows while it runs.</summary>
internal sealed class ImportContext(
    Archive archive,
    WorkspaceCaller caller,
    Project project,
    Dictionary<string, ZipArchiveEntry> entries,
    Dictionary<string, Guid> plan,
    Dictionary<Guid, Guid> oldDocuments,
    Dictionary<string, string> byName,
    Dictionary<string, string> imagesByName,
    Dictionary<string, ManifestDocument> manifestDocuments,
    Dictionary<Guid, Guid> sectionIds,
    SourceMap sourceIds,
    ReportBuilder report)
{
    public Archive Archive { get; } = archive;
    public WorkspaceCaller Caller { get; } = caller;
    public Project Project { get; } = project;
    public Dictionary<string, ZipArchiveEntry> Entries { get; } = entries;
    public Dictionary<string, Guid> Plan { get; } = plan;
    public Dictionary<Guid, Guid> OldDocuments { get; } = oldDocuments;
    public Dictionary<string, string> ByName { get; } = byName;
    public Dictionary<string, string> ImagesByName { get; } = imagesByName;
    public Dictionary<string, ManifestDocument> ManifestDocuments { get; } = manifestDocuments;
    public Dictionary<Guid, Guid> SectionIds { get; } = sectionIds;
    public SourceMap SourceIds { get; } = sourceIds;
    public ReportBuilder Report { get; } = report;
    public Dictionary<string, Guid> StoredImages { get; } = new(ArchivePaths.Comparer);
    public HashSet<string> UsedImages { get; } = new(ArchivePaths.Comparer);

    /// <summary>Images an earlier attempt of this import stored, with the document that holds each.</summary>
    public Dictionary<string, Guid> EarlierImages { get; } = new(ArchivePaths.Comparer);
    public Dictionary<(string From, string Ref), string> ImageRefs { get; } = [];
    public List<(LiveSection Section, ManifestDocument? Described)> CreatedSections { get; } = [];
    public List<ArchiveCreatedDocument> CreatedDocuments { get; } = [];
    public int FilesStored { get; private set; }
    public int SectionsCreated { get; private set; }

    private readonly Dictionary<Guid, bool> _documents = [];
    private readonly Dictionary<Guid, bool> _users = [];

    public void Created(string path, Document document, int sectionsCreated, int filesStored)
    {
        CreatedDocuments.Add(new ArchiveCreatedDocument(path, document.Id, document.Title));
        SectionsCreated += sectionsCreated;
        FilesStored += filesStored;
    }

    public bool KnownDocument(Guid id) => _documents.GetValueOrDefault(id);

    public bool KnownUser(Guid id) => _users.GetValueOrDefault(id);

    /// <summary>
    /// Looks up, once each, the documents and people a converted file mentions or links to outside the archive:
    /// a document stays only when it is in this workspace and outside the trash, a person only when a member.
    /// </summary>
    public async Task PrepareMentionsAsync(JsonNode json, IDocumentRepository documents, IAccessControlService access, CancellationToken cancellationToken)
    {
        var documentIds = new HashSet<Guid>();
        var userIds = new HashSet<Guid>();
        Collect(json, documentIds, userIds);
        documentIds.ExceptWith(OldDocuments.Keys);
        documentIds.ExceptWith(_documents.Keys);
        userIds.ExceptWith(_users.Keys);
        if (documentIds.Count > 0)
        {
            var found = (await documents.GetByIdsAsync(documentIds.ToList(), cancellationToken)).ToDictionary(d => d.Id);
            foreach (var id in documentIds)
                _documents[id] = found.TryGetValue(id, out var d) && d.WorkspaceId == Caller.Workspace.Id && !d.IsTrashed;
        }
        foreach (var id in userIds.Take(500))
            _users[id] = await access.GetMembershipAsync(id, Caller.Workspace.Id, cancellationToken) is not null;
    }

    private static void Collect(JsonNode? node, HashSet<Guid> documentIds, HashSet<Guid> userIds)
    {
        switch (node)
        {
            case JsonObject obj:
                var type = obj["type"] is JsonValue t && t.TryGetValue<string>(out var s) ? s : null;
                if (type == "mention" && obj["attrs"] is JsonObject attrs && attrs["id"] is JsonValue idValue
                    && idValue.TryGetValue<string>(out var raw) && Guid.TryParse(raw, out var id))
                {
                    var kind = attrs["kind"] is JsonValue k && k.TryGetValue<string>(out var ks) ? ks : "user";
                    if (kind is "document" or "user")
                        (kind == "document" ? documentIds : userIds).Add(id);
                }
                if (type == "link" && obj["attrs"] is JsonObject linkAttrs && linkAttrs["href"] is JsonValue href
                    && href.TryGetValue<string>(out var h) && h.StartsWith("arxtic-document:", StringComparison.Ordinal)
                    && Guid.TryParse(h["arxtic-document:".Length..], out var linked))
                    documentIds.Add(linked);
                foreach (var (_, child) in obj)
                    Collect(child, documentIds, userIds);
                break;
            case JsonArray array:
                foreach (var child in array)
                    Collect(child, documentIds, userIds);
                break;
        }
    }
}

/// <summary>The report's skipped entries, capped at <see cref="ArchiveReport.MaxListed"/>; the count isn't.</summary>
internal sealed class ReportBuilder
{
    private readonly List<ArchiveSkip> _skipped = [];

    public int Count { get; private set; }

    public void Skip(string path, string reason)
    {
        Count++;
        if (_skipped.Count < ArchiveReport.MaxListed)
            _skipped.Add(new ArchiveSkip(TextCut.Prefix(path, 500), reason));
    }

    public ArchiveReport Build() => new() { SkippedCount = Count, Skipped = _skipped.ToList() };
}
