using Arxtic.Application.Common;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.LiveSections;

/// <summary>What in the document a post is about, for programs.</summary>
public sealed record PostedItem(Guid? SectionId = null, Guid? SuggestionId = null, Guid? VersionId = null);

/// <summary>
/// Posts to a project's channel, if it has one that wants the event (CONTRACTS C47): never about a restricted document,
/// because anyone may read the channel. A failure is logged, and doesn't fail what the post is about.
/// </summary>
public sealed class ProjectPosts(
    IProjectRepository projects,
    IWorkspaceRepository workspaces,
    ILiveSectionRepository sections,
    IChannels channels,
    IOptions<AppOptions> app,
    ILogger<ProjectPosts> logger)
{
    /// <param name="query">What the link opens in the document, as its query string.</param>
    public async Task PostAsync(
        Document document, string postEvent, string text, string detail, string query, PostedItem item, CancellationToken cancellationToken)
    {
        if (document.Restricted)
            return;
        try
        {
            if (await projects.GetByIdAsync(document.ProjectId, cancellationToken) is not { } project ||
                await workspaces.GetByIdAsync(document.WorkspaceId, cancellationToken) is not { } workspace)
                return;
            await channels.PostAsync(project.Id, new ChannelMessage(postEvent, text)
            {
                Url = app.Value.BuildUrl($"/w/{workspace.Slug}/d/{document.Id}?{query}"),
                Place = $"{document.Title} · {project.Name}",
                Detail = detail,
                Item = new
                {
                    Workspace = workspace.Slug, ProjectId = project.Id, DocumentId = document.Id, item.SectionId, item.SuggestionId, item.VersionId
                }
            }, cancellationToken);
            // The posts are in the same context.
            await sections.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Couldn't post {Event} of document {DocumentId}", postEvent, document.Id);
        }
    }
}
