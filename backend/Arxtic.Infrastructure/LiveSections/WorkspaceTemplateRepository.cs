using Arxtic.Domain.LiveSections;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.LiveSections;

/// <summary>A workspace's own templates (CONTRACTS C14.1), in the live sections context.</summary>
public sealed class WorkspaceTemplateRepository(LiveSectionsDbContext db) : IWorkspaceTemplateRepository
{
    public async Task<IReadOnlyList<WorkspaceTemplateSummary>> ListAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await db.WorkspaceTemplates.AsNoTracking()
            .Where(t => t.WorkspaceId == workspaceId)
            .OrderByDescending(t => t.CreatedAt).ThenBy(t => t.Id)
            .Select(t => new WorkspaceTemplateSummary(t.Id, t.Name, t.Description, t.Sections, t.CreatedByUserId, t.CreatedAt, t.UpdatedAt))
            .ToListAsync(cancellationToken);

    public Task<WorkspaceTemplate?> GetAsync(Guid workspaceId, Guid id, CancellationToken cancellationToken = default) =>
        db.WorkspaceTemplates.FirstOrDefaultAsync(t => t.Id == id && t.WorkspaceId == workspaceId, cancellationToken);

    public Task<int> CountAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        db.WorkspaceTemplates.CountAsync(t => t.WorkspaceId == workspaceId, cancellationToken);

    public async Task AddAsync(WorkspaceTemplate template, CancellationToken cancellationToken = default) =>
        await db.WorkspaceTemplates.AddAsync(template, cancellationToken);

    public async Task DeleteAsync(WorkspaceTemplate template, CancellationToken cancellationToken = default)
    {
        await db.WorkspaceTemplates.Where(t => t.Id == template.Id).ExecuteDeleteAsync(cancellationToken);
        db.Entry(template).State = EntityState.Detached;
    }

    public Task<int> DeleteByWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        db.WorkspaceTemplates.Where(t => t.WorkspaceId == workspaceId).ExecuteDeleteAsync(cancellationToken);

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => db.SaveChangesAsync(cancellationToken);
}
