using Arxtic.Domain.Users;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Authorization;

public static class SignedInUser
{
    /// <summary>The signed-in person, whom the sign-in saved before any handler runs.</summary>
    public static async Task<User> RequireAsync(this IUserRepository users, string sub, CancellationToken cancellationToken) =>
        await users.GetBySubAsync(sub, cancellationToken) ?? throw new RuleException(403, "User not found.");
}
