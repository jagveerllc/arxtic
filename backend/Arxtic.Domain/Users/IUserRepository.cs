namespace Arxtic.Domain.Users;

/// <summary>People who signed in. The sign-in writes them.</summary>
public interface IUserRepository
{
    Task<User?> GetBySubAsync(string sub, CancellationToken cancellationToken = default);

    Task<User?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<User>> ListBySubsAsync(IReadOnlyCollection<string> subs, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<User>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default);

    /// <summary>
    /// The people whose verified email equals <paramref name="email"/>, ignoring case. More than one means the address can't
    /// say who.
    /// </summary>
    Task<IReadOnlyList<User>> ListByVerifiedEmailAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>The person has their notifications in front of them (at once).</summary>
    Task SeeNotificationsAsync(Guid id, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>An email covers the person's notifications up to <paramref name="to"/> (at once).</summary>
    Task SetNotificationsMailedAsync(Guid id, DateTime to, CancellationToken cancellationToken = default);
}
