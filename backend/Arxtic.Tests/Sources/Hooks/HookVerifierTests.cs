using System.Security.Cryptography;
using System.Text;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Sources.Hooks;

/// <summary>CONTRACTS C34.3: each mode's proof, right, wrong, absent and malformed; a verifier never throws.</summary>
public class HookVerifierTests
{
    private const string Secret = "s3cr3t-s3cr3t-s3cr3t-s3cr3t-s3cr3t-s3cr3t-x";
    private static readonly byte[] SecretBytes = Encoding.UTF8.GetBytes(Secret);
    private static readonly byte[] Body = """{"ref":"refs/heads/main"}"""u8.ToArray();

    private static HookRequest Request(Dictionary<string, string>? headers = null, byte[]? body = null, string? pathToken = null) =>
        new(new Dictionary<string, string>(headers ?? [], StringComparer.OrdinalIgnoreCase), body ?? Body, pathToken, DateTimeOffset.UtcNow);

    private static string Sign(byte[] body, string secret = Secret) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    [Theory]
    [InlineData("Authorization", "Bearer " + Secret)]
    [InlineData("authorization", "bearer " + Secret)]
    [InlineData("X-Arxtic-Hook-Token", Secret)]
    [InlineData("x-arxtic-hook-token", "  " + Secret + " ")]
    public void Token_InAHeader_IsAccepted(string header, string value) =>
        new TokenHookVerifier().Verify(Request(new() { [header] = value }), SecretBytes).Valid.Should().BeTrue();

    [Fact]
    public void Token_InThePath_IsAccepted() =>
        new TokenHookVerifier().Verify(Request(pathToken: Secret), SecretBytes).Should().Be(new HookVerdict(true, null));

    [Theory]
    [InlineData("Authorization", "Bearer wrong")]
    [InlineData("Authorization", "Basic " + Secret)]
    [InlineData("Authorization", "Bearer ")]
    [InlineData("X-Arxtic-Hook-Token", "")]
    [InlineData("X-Arxtic-Hook-Token", Secret + "x")]
    [InlineData("X-Other", Secret)]
    public void Token_WrongOrAbsent_IsRefused(string header, string value) =>
        new TokenHookVerifier().Verify(Request(new() { [header] = value }), SecretBytes).Should().Be(HookVerdict.Invalid);

    [Fact]
    public void Token_ThePathWins_OverAHeader()
    {
        var verifier = new TokenHookVerifier();
        verifier.Verify(Request(new() { ["X-Arxtic-Hook-Token"] = Secret }, pathToken: "wrong"), SecretBytes).Valid.Should().BeFalse();
        verifier.Verify(Request(new() { ["X-Arxtic-Hook-Token"] = "wrong" }, pathToken: Secret), SecretBytes).Valid.Should().BeTrue();
    }

    [Fact]
    public void Token_AnEmptySecret_NeverMatchesAnEmptyToken() =>
        new TokenHookVerifier().Verify(Request(new() { ["X-Arxtic-Hook-Token"] = "" }), []).Valid.Should().BeFalse();

    [Fact]
    public void GitHub_ARightSignature_IsAccepted_WithTheDeliveryAsKey()
    {
        var verdict = new GitHubHookVerifier().Verify(
            Request(new() { ["X-Hub-Signature-256"] = Sign(Body), ["X-GitHub-Delivery"] = "72d3162e-cc78-11e3-81ab-4c9367dc0958" }),
            SecretBytes);

        verdict.Should().Be(new HookVerdict(true, "72d3162e-cc78-11e3-81ab-4c9367dc0958"));
    }

    [Fact]
    public void GitHub_UpperCaseHex_IsAccepted() =>
        new GitHubHookVerifier().Verify(Request(new() { ["X-Hub-Signature-256"] = "sha256=" + Sign(Body)[7..].ToUpperInvariant() }), SecretBytes)
            .Should().Be(new HookVerdict(true, null));

    [Fact]
    public void GitHub_AChangedBody_IsRefused()
    {
        var signature = Sign(Body);
        var changed = """{"ref":"refs/heads/evil"}"""u8.ToArray();

        new GitHubHookVerifier().Verify(Request(new() { ["X-Hub-Signature-256"] = signature }, changed), SecretBytes)
            .Should().Be(HookVerdict.Invalid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha256=")]
    [InlineData("sha1=0123456789abcdef0123456789abcdef01234567")]
    [InlineData("sha256=zz")]
    [InlineData("sha256=0123")]
    [InlineData("sha256=gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    public void GitHub_AMalformedOrAbsentSignature_IsRefused_WithoutThrowing(string? signature)
    {
        var headers = signature is null ? new Dictionary<string, string>() : new() { ["X-Hub-Signature-256"] = signature };
        new GitHubHookVerifier().Verify(Request(headers), SecretBytes).Should().Be(HookVerdict.Invalid);
    }

    [Fact]
    public void GitHub_AnotherSecretsSignature_IsRefused() =>
        new GitHubHookVerifier().Verify(Request(new() { ["X-Hub-Signature-256"] = Sign(Body, "another") }), SecretBytes)
            .Should().Be(HookVerdict.Invalid);

    [Fact]
    public void GitHub_ATokenProof_IsRefused()
    {
        var verifier = new GitHubHookVerifier();
        verifier.Verify(Request(new() { ["Authorization"] = "Bearer " + Secret }), SecretBytes).Valid.Should().BeFalse();
        verifier.Verify(Request(new() { ["X-Hub-Signature-256"] = Sign(Body) }, pathToken: Secret), SecretBytes).Valid.Should().BeFalse();
    }

    [Fact]
    public void Registry_HasEveryMode_AndTheGitHubFilter()
    {
        var verifiers = new HookVerifiers();

        verifiers.Modes.Should().BeEquivalentTo([HookMode.Token, HookMode.GitHub, HookMode.Jira, HookMode.Linear]);
        verifiers.For(HookMode.Token).Should().BeOfType<TokenHookVerifier>();
        verifiers.For(HookMode.Jira).Should().BeOfType<JiraHookVerifier>();
        verifiers.For(HookMode.Linear).Should().BeOfType<LinearHookVerifier>();
        verifiers.FilterFor(HookMode.Jira).Should().BeNull("Jira's webhook JQL decides what sends one");
        verifiers.FilterFor(HookMode.GitHub).Should().BeOfType<GitHubHookEventFilter>();
        verifiers.FilterFor(HookMode.Token).Should().BeNull();
    }

    [Fact]
    public void Secrets_HaveTheContractsShapes()
    {
        HookSecrets.NewHookId().Should().MatchRegex("^[A-Za-z0-9_-]{22}$");
        HookSecrets.NewSecret().Should().MatchRegex("^[A-Za-z0-9_-]{43}$");
        HookSecrets.DummySecret.Length.Should().Be(43);
        HookSecrets.IsWellFormedHookId(HookSecrets.NewHookId()).Should().BeTrue();
        HookSecrets.IsWellFormedHookId("short").Should().BeFalse();
        HookSecrets.IsWellFormedHookId("abcdefghijklmnopqrstu/").Should().BeFalse();
        HookSecrets.LogPrefix("abcdefghijklmnopqrstuv").Should().Be("abcdef");
    }
}
