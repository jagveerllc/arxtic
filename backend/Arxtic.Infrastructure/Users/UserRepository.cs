using Arxtic.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Users;

public sealed class UserRepository(UsersDbContext db) : IUserRepository
{
    public Task<User?> GetBySubAsync(string sub, CancellationToken cancellationToken = default) =>
        db.Users.FirstOrDefaultAsync(x => x.Sub == sub, cancellationToken);

    public Task<User?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        db.Users.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<IReadOnlyList<User>> ListBySubsAsync(IReadOnlyCollection<string> subs, CancellationToken cancellationToken = default) =>
        await db.Users.AsNoTracking().Where(x => subs.Contains(x.Sub)).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<User>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default)
    {
        var wanted = ids.ToList();
        return await db.Users.AsNoTracking().Where(x => wanted.Contains(x.Id)).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<User>> ListByVerifiedEmailAsync(string email, CancellationToken cancellationToken = default)
    {
        var normalized = email.Trim().ToLowerInvariant();
        return await db.Users.AsNoTracking()
            .Where(x => x.EmailVerified && x.Email != null && x.Email.ToLower() == normalized)
            .Take(2)
            .ToListAsync(cancellationToken);
    }

    public async Task SeeNotificationsAsync(Guid id, DateTime now, CancellationToken cancellationToken = default) =>
        await db.Users.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.NotificationsSeenAt, now), cancellationToken);

    public async Task SetNotificationsMailedAsync(Guid id, DateTime to, CancellationToken cancellationToken = default) =>
        await db.Users.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.NotificationsMailedAt, to), cancellationToken);
}
