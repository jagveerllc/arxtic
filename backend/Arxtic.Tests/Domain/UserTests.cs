using Arxtic.Domain.Users;
using Xunit;

namespace Arxtic.Tests.Domain;

public sealed class UserTests
{
    [Fact]
    public void ANewPerson_IsWhatTheTokenSays()
    {
        var user = new User("user|123", "Ada", "ada@example.com", "https://example.com/pic.jpg", emailVerified: true);

        Assert.NotEqual(Guid.Empty, user.Id);
        Assert.Equal(("user|123", "Ada", "ada@example.com", "https://example.com/pic.jpg"), (user.Sub, user.Name, user.Email, user.PictureUrl));
        Assert.True(user.EmailVerified);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void APersonWithoutAnId_IsRefused(string? sub) =>
        Assert.ThrowsAny<ArgumentException>(() => new User(sub!, "Ada", "ada@example.com"));

    [Fact]
    public void EachSignIn_BringsThemUpToDate_AndWhatTheTokenLeavesOutStays()
    {
        var user = new User("user|123", "Ada", "ada@example.com", "https://example.com/pic.jpg", emailVerified: true);

        user.Update("Ada L.", "lovelace@example.com", emailVerified: false, "https://example.com/new.jpg");
        Assert.Equal(("Ada L.", "lovelace@example.com", "https://example.com/new.jpg"), (user.Name, user.Email, user.PictureUrl));
        Assert.False(user.EmailVerified, "a new address is as verified as the token says");

        user.Update(null, null, emailVerified: true, null);
        Assert.Equal(("Ada L.", "lovelace@example.com", "https://example.com/new.jpg"), (user.Name, user.Email, user.PictureUrl));
        Assert.False(user.EmailVerified, "without an address there is nothing to verify");
    }

    [Theory]
    [InlineData("Ada", "Ada")]
    [InlineData(null, "Someone")]
    [InlineData(" ", "Someone")]
    public void OthersSee_TheirNameOnly(string? name, string shown) =>
        Assert.Equal(shown, new User("user|123", name, "ada@example.com").DisplayName);
}
