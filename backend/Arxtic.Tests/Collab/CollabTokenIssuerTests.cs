using System.Text;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Infrastructure.Collab;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Arxtic.Tests.Collab;

/// <summary>Collab tokens (CONTRACTS C6): what the collab service verifies.</summary>
public class CollabTokenIssuerTests
{
    private const string Secret = "a-token-secret-that-is-long-enough-1234";
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 9, 30, 0, TimeSpan.Zero);
    private readonly CollabTokenSubject _subject = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DocumentAccessLevel.Edit, "Ada Lovelace");

    [Fact]
    public async Task Token_IsHs256_WithTheC6Claims()
    {
        var issued = Issuer().Issue(_subject);

        var token = new JsonWebToken(issued.Token);
        token.Alg.Should().Be("HS256");
        token.Typ.Should().Be("JWT");
        var result = await Validate(issued.Token, Secret);
        result.IsValid.Should().BeTrue(result.Exception?.Message);
        token.Issuer.Should().Be("arxtic-api");
        token.Audiences.Should().Equal("arxtic-collab");
        token.Subject.Should().Be(_subject.UserId.ToString());
        token.GetClaim("doc").Value.Should().Be(_subject.DocumentId.ToString());
        token.GetClaim("ws").Value.Should().Be(_subject.WorkspaceId.ToString());
        token.GetClaim("acc").Value.Should().Be("edit");
        token.GetClaim("name").Value.Should().Be("Ada Lovelace");
        token.GetClaim("color").Value.Should().Be(CollabTokenIssuer.ColorFor(_subject.UserId));
        token.Id.Should().MatchRegex("^[0-9a-f]{32}$");
        token.IssuedAt.Should().Be(Now.UtcDateTime);
        token.GetPayloadValue<long>("iat_ms").Should().Be(Now.ToUnixTimeMilliseconds(), "revocation compares milliseconds");
        token.ValidTo.Should().Be(Now.UtcDateTime.AddSeconds(900), "exp is at most iat + 900");
        issued.ExpiresAt.Should().Be(Now.AddMinutes(15));
    }

    [Fact]
    public void TheIssueTime_IsWhenTheRequestBegan_WhenGiven()
    {
        var began = Now.AddMilliseconds(-1234);

        var token = new JsonWebToken(Issuer().Issue(_subject with { IssuedAt = began }).Token);

        token.GetPayloadValue<long>("iat_ms").Should().Be(began.ToUnixTimeMilliseconds());
        token.GetPayloadValue<long>("iat").Should().Be(began.ToUnixTimeSeconds());
        token.GetPayloadValue<long>("exp").Should().Be(began.ToUnixTimeSeconds() + 900);
    }

    [Theory]
    [InlineData(DocumentAccessLevel.View, "view")]
    [InlineData(DocumentAccessLevel.Comment, "comment")]
    [InlineData(DocumentAccessLevel.Edit, "edit")]
    public void Access_IsLowercase(DocumentAccessLevel access, string expected) =>
        new JsonWebToken(Issuer().Issue(_subject with { Access = access }).Token).GetClaim("acc").Value.Should().Be(expected);

    [Fact]
    public async Task Token_DoesNotVerify_WithAnotherSecret()
    {
        var issued = Issuer().Issue(_subject);

        (await Validate(issued.Token, "another-secret-that-is-long-enough-12345")).IsValid.Should().BeFalse();
    }

    [Fact]
    public void EveryToken_HasItsOwnId()
    {
        var issuer = Issuer();

        new JsonWebToken(issuer.Issue(_subject).Token).Id.Should().NotBe(new JsonWebToken(issuer.Issue(_subject).Token).Id);
    }

    [Fact]
    public void Color_IsStablePerUser_AndAHexColor()
    {
        var user = Guid.NewGuid();

        CollabTokenIssuer.ColorFor(user).Should().Be(CollabTokenIssuer.ColorFor(user));
        CollabTokenIssuer.ColorFor(user).Should().MatchRegex("^#[0-9a-f]{6}$");
        Enumerable.Range(0, 200).Select(_ => CollabTokenIssuer.ColorFor(Guid.NewGuid())).Distinct().Count()
            .Should().BeGreaterThan(6, "users get different colors");
    }

    [Fact]
    public void WithoutASecret_IsCollabUnavailable()
    {
        var issuer = new CollabTokenIssuer(Options.Create(new CollabOptions()), new FixedTime(Now));

        var act = () => issuer.Issue(_subject);

        act.Should().Throw<CollabUnavailableException>().Which.Code.Should().Be("collab-unavailable");
    }

    private static CollabTokenIssuer Issuer() =>
        new(Options.Create(new CollabOptions { TokenSecret = Secret }), new FixedTime(Now));

    private static Task<TokenValidationResult> Validate(string token, string secret) =>
        new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = "arxtic-api",
            ValidAudience = "arxtic-collab",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidateLifetime = false
        });

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
