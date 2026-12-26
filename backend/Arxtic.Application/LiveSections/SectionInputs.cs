using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.LiveSections;

/// <summary>An input as a request gives it: a source or an upstream section, on unless <c>Enabled</c> is false.</summary>
public sealed record SectionInputRequest(SectionInputKind Kind, Guid? SourceId, Guid? SectionId, bool? Enabled);

/// <summary>
/// Checks a request's inputs: every source and upstream section must be in the caller's workspace. Sources may come
/// from any project of the workspace. A new source input starts from the source's latest snapshot.
/// </summary>
public sealed class SectionInputs(
    ISourceRepository sources, ISourceSnapshotRepository snapshots, IProjectRepository projects, ILiveSectionRepository sections,
    IDocumentRepository documents)
{
    /// <exception cref="ArgumentException">An input names nothing, or something outside the workspace.</exception>
    public async Task<IReadOnlyList<SectionInputSpec>> ResolveAsync(
        Guid workspaceId, Guid? documentId, IReadOnlyList<SectionInputRequest>? inputs, CancellationToken cancellationToken)
    {
        if (inputs is null || inputs.Count == 0)
            return [];
        if (inputs.Count > LiveSection.MaxInputs)
            throw new RuleException(400, $"A section reads at most {LiveSection.MaxInputs} inputs.");

        var specs = new List<SectionInputSpec>(inputs.Count);
        var projectWorkspaces = new Dictionary<Guid, Guid?>();
        foreach (var input in inputs)
        {
            switch (input.Kind)
            {
                case SectionInputKind.Source when input.SourceId is { } sourceId && sourceId != Guid.Empty:
                    var source = await sources.GetByIdAsync(sourceId, cancellationToken);
                    if (source is null)
                        throw new RuleException(400, $"Source {sourceId} doesn't exist in this workspace.");
                    if (!projectWorkspaces.TryGetValue(source.ProjectId, out var owner))
                        projectWorkspaces[source.ProjectId] = owner = (await projects.GetByIdAsync(source.ProjectId, cancellationToken))?.WorkspaceId;
                    if (owner != workspaceId)
                        throw new RuleException(400, $"Source {sourceId} doesn't exist in this workspace.");
                    // The section's first run reads the latest content; a check that finds it again isn't news.
                    var latest = await snapshots.GetLatestSucceededAsync(sourceId, cancellationToken);
                    specs.Add(new SectionInputSpec(SectionInputKind.Source, sourceId, input.Enabled ?? true, latest?.Id));
                    break;

                case SectionInputKind.Section when input.SectionId is { } upstreamId && upstreamId != Guid.Empty:
                    var upstream = await sections.GetByIdAsync(upstreamId, cancellationToken);
                    if (upstream is null || upstream.WorkspaceId != workspaceId || !await MayReadAsync(documentId, upstream, cancellationToken))
                        throw new RuleException(400, $"Live section {upstreamId} doesn't exist in this workspace.");
                    specs.Add(new SectionInputSpec(SectionInputKind.Section, upstreamId, input.Enabled ?? true));
                    break;

                default:
                    throw new RuleException(400, "Each input needs a sourceId (kind Source) or a sectionId (kind Section).");
            }
        }
        return specs;
    }

    /// <summary>A restricted document's sections are read only in that document (CONTRACTS C16.9): what reads them shows what they say.</summary>
    private async Task<bool> MayReadAsync(Guid? documentId, LiveSection upstream, CancellationToken cancellationToken) =>
        upstream.DocumentId == documentId || await documents.GetByIdAsync(upstream.DocumentId, cancellationToken) is { Restricted: false };
}
