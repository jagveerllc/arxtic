using System.Text.Json;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;

namespace Arxtic.Application.Documents.Versions;

/// <summary>A version (CONTRACTS C12 <c>Version</c>).</summary>
public sealed record VersionView(
    Guid Id,
    int Number,
    DocumentVersionReason Reason,
    string? Name,
    string? Summary,
    DateTime CreatedAt,
    IReadOnlyList<UserRef> Editors,
    Guid? SuggestionId);

/// <summary>A version with its content: the document JSON (Tiptap <c>JSONContent</c>) and the accepted Markdown.</summary>
public sealed record VersionContentView(VersionView Version, JsonElement Content, string Markdown);

/// <summary>Builds version views, with the editors' names.</summary>
public sealed class VersionViewBuilder(IUserRepository users)
{
    public async Task<IReadOnlyList<VersionView>> ViewsAsync(IReadOnlyList<DocumentVersionInfo> versions, CancellationToken cancellationToken)
    {
        var ids = versions.SelectMany(v => v.EditorUserIds).Distinct().ToList();
        var people = ids.Count == 0
            ? new Dictionary<Guid, UserRef>()
            : (await users.GetByIdsAsync(ids, cancellationToken)).ToDictionary(u => u.Id, UserRef.From);
        return versions.Select(v => new VersionView(
                v.Id, v.Number, v.Reason, v.Name, v.Summary, v.CreatedAt,
                v.EditorUserIds.Select(id => people.GetValueOrDefault(id) ?? UserRef.Unknown(id)).ToList(),
                v.SuggestionId))
            .ToList();
    }

    public async Task<VersionView> ViewAsync(DocumentVersionInfo version, CancellationToken cancellationToken) =>
        (await ViewsAsync([version], cancellationToken))[0];
}
