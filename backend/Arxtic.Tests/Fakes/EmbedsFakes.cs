using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;

namespace Arxtic.Tests.Fakes;

/// <summary>
/// <c>section_embeds</c> in memory (CONTRACTS C42.4), over the documents and live sections the tests keep in memory:
/// the same rules as the SQL (the picker's search, the hosts outside the trash in the section's workspace).
/// </summary>
public sealed class InMemorySectionEmbedRepository(InMemoryDocumentRepository documents, LiveSectionStore sections) : ISectionEmbedRepository
{
    public List<SectionEmbed> Rows { get; } = [];
    public HashSet<(Guid DocumentId, Guid SectionId)> Values { get; } = [];
    public Dictionary<string, ProjectionCursor> Cursors { get; } = [];

    public Task<IReadOnlyList<ProjectionEmbeds>> ListUpdatedAsync(
        ProjectionCursor after, TimeSpan settle, int limit, CancellationToken cancellationToken = default)
    {
        var settled = DateTime.UtcNow - settle;
        var list = documents.Projections
            .Where(p => p.Value.UpdatedAt < settled && (p.Value.UpdatedAt > after.UpdatedAt || (p.Value.UpdatedAt == after.UpdatedAt && p.Key.CompareTo(after.DocumentId) > 0)))
            .Select(p => (Id: p.Key, p.Value.UpdatedAt, p.Value.Projection, Document: documents.Documents.FirstOrDefault(d => d.Id == p.Key)))
            .Where(p => p.Document is not null)
            .OrderBy(p => p.UpdatedAt).ThenBy(p => p.Id)
            .Take(limit)
            .Select(p => new ProjectionEmbeds(p.Id, p.Document!.WorkspaceId, p.UpdatedAt,
                p.Projection.Embeds.Select(e => new HostEmbed(e.Block, e.SectionId)).ToList()))
            .ToList();
        return Task.FromResult<IReadOnlyList<ProjectionEmbeds>>(list);
    }

    public Task<ProjectionCursor?> GetCursorAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(Cursors.TryGetValue(name, out var cursor) ? cursor : null);

    public Task SetCursorAsync(string name, ProjectionCursor cursor, CancellationToken cancellationToken = default)
    {
        Cursors[name] = cursor;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SectionEmbed>> ListByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SectionEmbed>>(Rows.Where(r => r.DocumentId == documentId).OrderBy(r => r.BlockId, StringComparer.Ordinal).ToList());

    public Task ReplaceAsync(
        Guid documentId, Guid workspaceId, IReadOnlyList<HostEmbed> embeds, IReadOnlyDictionary<Guid, Guid> sources, DateTime now,
        CancellationToken cancellationToken = default)
    {
        var wanted = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var embed in embeds)
            wanted.TryAdd(embed.Block, embed.SectionId);
        // As the repository: a section's document is remembered by any row of the workspace, whatever its block.
        var remembered = Rows.Where(r => r.WorkspaceId == workspaceId && r.SourceDocumentId is not null)
            .GroupBy(r => r.SectionId).ToDictionary(g => g.Key, g => g.MaxBy(r => r.LastSeenAt)!.SourceDocumentId);
        Rows.RemoveAll(r => r.DocumentId == documentId && !wanted.ContainsKey(r.BlockId));
        foreach (var (block, sectionId) in wanted)
        {
            Guid? source = sources.TryGetValue(sectionId, out var s) ? s : remembered.GetValueOrDefault(sectionId);
            if (Rows.FirstOrDefault(r => r.DocumentId == documentId && r.BlockId == block) is { } row)
                row.Seen(sectionId, source, now);
            else
                Rows.Add(new SectionEmbed(documentId, block, sectionId, workspaceId, source, now));
        }
        return Task.CompletedTask;
    }

    public Task<Guid?> GetSourceDocumentAsync(Guid documentId, Guid sectionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Rows.Where(r => r.DocumentId == documentId && r.SectionId == sectionId && r.SourceDocumentId != null)
            .OrderByDescending(r => r.LastSeenAt).Select(r => r.SourceDocumentId).FirstOrDefault());

    public Task<IReadOnlyList<EmbeddableSectionRow>> SearchSectionsAsync(
        Guid workspaceId, string? query, IReadOnlyCollection<Guid> excluded, Guid? valuesFor, int limit,
        CancellationToken cancellationToken = default)
    {
        var q = query?.Trim() ?? "";
        var rows = sections.Sections
            .Where(s => s.WorkspaceId == workspaceId && s.Status != LiveSectionStatus.Detached && !excluded.Contains(s.DocumentId))
            .Select(s => (Section: s, Document: documents.Documents.FirstOrDefault(d => d.Id == s.DocumentId)))
            .Where(x => x.Document is { IsTrashed: false } d && d.WorkspaceId == workspaceId)
            .Where(x => q.Length == 0 || x.Section.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || x.Document!.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Where(x => valuesFor is null || ValueOf(x.Section) is not null && MayShow(valuesFor.Value, x.Document!))
            .OrderByDescending(x => x.Section.LastChangedAt).ThenBy(x => x.Section.Title, StringComparer.Ordinal).ThenBy(x => x.Section.Id)
            .Take(limit)
            .Select(x => new EmbeddableSectionRow(x.Section.Id, x.Section.Title, x.Document!.Id, x.Document.Title, x.Section.Mode, x.Section.LastChangedAt,
                valuesFor is null ? null : ValueOf(x.Section)))
            .ToList();
        return Task.FromResult<IReadOnlyList<EmbeddableSectionRow>>(rows);
    }

    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> ListHostsAsync(
        Guid workspaceId, IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default)
    {
        var shown = Values.Where(v => sections.Sections.Any(s => s.Id == v.SectionId && s.DocumentId != v.DocumentId)
                                      && StoredValues(v.DocumentId).Any(s => s.SectionId == v.SectionId));
        var result = Rows.Where(r => r.WorkspaceId == workspaceId).Select(r => (r.DocumentId, r.SectionId)).Concat(shown)
            .Where(r => sectionIds.Contains(r.SectionId)
                        && documents.Documents.FirstOrDefault(d => d.Id == r.DocumentId) is { IsTrashed: false } d && d.WorkspaceId == workspaceId)
            .GroupBy(r => r.SectionId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Guid>)g.Select(r => r.DocumentId).Distinct().OrderBy(id => id).ToList());
        return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>>(result);
    }

    public Task KeepValuesAsync(Guid documentId, IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default)
    {
        Values.UnionWith(sectionIds.Select(id => (documentId, id)));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Guid>> ListKeptValuesAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Values.Where(v => v.DocumentId == documentId).Select(v => v.SectionId).ToList());

    public Task<IReadOnlyList<OutdatedValue>> ListOutdatedValuesAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default)
    {
        var rows =
            from kept in Values
            join host in documents.Documents on kept.DocumentId equals host.Id
            join section in sections.Sections on kept.SectionId equals section.Id
            join source in documents.Documents on section.DocumentId equals source.Id
            where (documentIds.Contains(host.Id) || documentIds.Contains(source.Id))
                  && !host.IsTrashed && !source.IsTrashed && section.WorkspaceId == host.WorkspaceId && MayShow(host.Id, source)
            let text = ValueOf(section)
            where text is not null && StoredValues(host.Id).Any(v => v.SectionId == section.Id && v.Text != text)
            select new OutdatedValue(host.Id, section.Id, text);
        return Task.FromResult<IReadOnlyList<OutdatedValue>>(rows.ToList());
    }

    private static bool MayShow(Guid host, Document source) => source.Id == host || !source.Restricted;

    private string? ValueOf(LiveSection section) =>
        documents.Projections.TryGetValue(section.DocumentId, out var stored) ? stored.Projection.Section(section.Id)?.Value : null;

    private IReadOnlyList<ProjectionValue> StoredValues(Guid documentId) =>
        documents.Projections.TryGetValue(documentId, out var stored) ? stored.Projection.Values : [];
}
