using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Sources;

/// <summary>Reads the rows that <see cref="IOutsideAccounts"/> writes, always fresh: another process may have changed them.</summary>
public sealed class ProjectAccountRepository(SourcesDbContext db) : IProjectAccountRepository
{
    private IQueryable<OutsideAccount> Accounts => db.OutsideAccounts.AsNoTracking();

    public Task<OutsideAccount?> FindAsync(Guid projectId, ConnectorType provider, CancellationToken ct)
    {
        var slug = ConnectorProviders.SlugOf(provider);
        return Accounts.SingleOrDefaultAsync(x => x.OwnerId == projectId && x.Provider == slug, ct);
    }

    public async Task<IReadOnlyList<OutsideAccount>> ListAsync(Guid projectId, CancellationToken ct) =>
        await Accounts.Where(x => x.OwnerId == projectId).OrderBy(x => x.Provider).ToListAsync(ct);

    public async Task<IReadOnlyList<OutsideAccount>> ListByAccountAsync(ConnectorType provider, string externalId, CancellationToken ct)
    {
        var slug = ConnectorProviders.SlugOf(provider);
        return await Accounts.Where(x => x.Provider == slug && x.ExternalId == externalId).OrderBy(x => x.ConnectedAt).ToListAsync(ct);
    }

    public Task SetRefusedAsync(IReadOnlyCollection<Guid> ids, DateTimeOffset? at, CancellationToken ct) =>
        db.OutsideAccounts.Where(x => ids.Contains(x.Id)).ExecuteUpdateAsync(set => set.SetProperty(x => x.RefusedAt, at), ct);
}
