using System.Security.Cryptography;
using System.Text;
using Arxtic.Application.Sources.Hooks;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Sources.Hooks;

/// <summary>
/// CONTRACTS C34.3 and C39: Jira's <c>X-Hub-Signature</c> and Linear's <c>Linear-Signature</c> with its 60-second
/// <c>webhookTimestamp</c>, right, wrong, absent and malformed. Each verifier accepts only its own mode's proof and
/// never throws.
/// </summary>
public class JiraLinearHookVerifierTests
{
    private const string Secret = "s3cr3t-s3cr3t-s3cr3t-s3cr3t-s3cr3t-s3cr3t-x";
    private const string LinearSecret = "lin_wh_0123456789abcdef0123456789abcdef";
    private static readonly byte[] SecretBytes = Encoding.UTF8.GetBytes(Secret);
    private static readonly byte[] LinearSecretBytes = Encoding.UTF8.GetBytes(LinearSecret);
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static readonly byte[] JiraBody =
        """{"timestamp":1796731200000,"webhookEvent":"jira:issue_updated","issue":{"id":"10002","key":"ENG-2"}}"""u8.ToArray();

    private static HookRequest Request(Dictionary<string, string> headers, byte[] body, string? pathToken = null, DateTimeOffset? at = null) =>
        new(new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase), body, pathToken, at ?? Now);

    private static string Hex(byte[] body, string secret) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    private static byte[] LinearBody(DateTimeOffset sentAt) => Encoding.UTF8.GetBytes(
        $$"""{"action":"update","type":"Issue","data":{"identifier":"ENG-7"},"organizationId":"org-1","webhookTimestamp":{{sentAt.ToUnixTimeMilliseconds()}},"webhookId":"wh-1"}""");

    // ---- Jira ----

    [Fact]
    public void Jira_ARightSignature_IsAccepted_WithTheWebhookIdentifierAsKey()
    {
        var verdict = new JiraHookVerifier().Verify(
            Request(new() { ["X-Hub-Signature"] = "sha256=" + Hex(JiraBody, Secret), ["X-Atlassian-Webhook-Identifier"] = "4f2b-1" }, JiraBody),
            SecretBytes);

        verdict.Should().Be(new HookVerdict(true, "4f2b-1"));
    }

    [Fact]
    public void Jira_WithoutAnIdentifier_IsAccepted_WithNoDeliveryKey() =>
        new JiraHookVerifier().Verify(Request(new() { ["x-hub-signature"] = "sha256=" + Hex(JiraBody, Secret).ToUpperInvariant() }, JiraBody), SecretBytes)
            .Should().Be(new HookVerdict(true, null));

    [Fact]
    public void Jira_AChangedBody_OrAnotherSecret_IsRefused()
    {
        var verifier = new JiraHookVerifier();
        var changed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(JiraBody).Replace("ENG-2", "ENG-3"));

        verifier.Verify(Request(new() { ["X-Hub-Signature"] = "sha256=" + Hex(JiraBody, Secret) }, changed), SecretBytes)
            .Should().Be(HookVerdict.Invalid);
        verifier.Verify(Request(new() { ["X-Hub-Signature"] = "sha256=" + Hex(JiraBody, "another") }, JiraBody), SecretBytes)
            .Should().Be(HookVerdict.Invalid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha256=")]
    [InlineData("sha1=0123456789abcdef0123456789abcdef01234567")]
    [InlineData("sha256=0123")]
    [InlineData("sha256=gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    public void Jira_AMalformedOrAbsentSignature_IsRefused_WithoutThrowing(string? signature)
    {
        var headers = signature is null ? new Dictionary<string, string>() : new() { ["X-Hub-Signature"] = signature };
        new JiraHookVerifier().Verify(Request(headers, JiraBody), SecretBytes).Should().Be(HookVerdict.Invalid);
    }

    [Fact]
    public void Jira_OtherModesProofs_AreRefused()
    {
        var verifier = new JiraHookVerifier();
        var signature = "sha256=" + Hex(JiraBody, Secret);

        verifier.Verify(Request(new() { ["X-Hub-Signature-256"] = signature }, JiraBody), SecretBytes).Valid.Should().BeFalse("GitHub's header");
        verifier.Verify(Request(new() { ["Authorization"] = "Bearer " + Secret }, JiraBody), SecretBytes).Valid.Should().BeFalse();
        verifier.Verify(Request(new() { ["X-Hub-Signature"] = signature }, JiraBody, pathToken: Secret), SecretBytes).Valid.Should().BeFalse();
        verifier.Verify(Request(new() { ["Linear-Signature"] = Hex(JiraBody, Secret) }, JiraBody), SecretBytes).Valid.Should().BeFalse();
    }

    // ---- Linear ----

    [Fact]
    public void Linear_ARightSignature_AndAFreshTimestamp_IsAccepted_WithTheDeliveryAsKey()
    {
        var body = LinearBody(Now.AddSeconds(-5));

        var verdict = new LinearHookVerifier().Verify(
            Request(new() { ["Linear-Signature"] = Hex(body, LinearSecret), ["Linear-Delivery"] = "234d1a4e-b617-4388-90fe-adc3633d6b72" }, body),
            LinearSecretBytes);

        verdict.Should().Be(new HookVerdict(true, "234d1a4e-b617-4388-90fe-adc3633d6b72"));
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(60)]
    [InlineData(0)]
    public void Linear_ATimestampWithinAMinute_EitherWay_IsAccepted(int seconds)
    {
        var body = LinearBody(Now.AddSeconds(seconds));
        new LinearHookVerifier().Verify(Request(new() { ["Linear-Signature"] = Hex(body, LinearSecret) }, body), LinearSecretBytes)
            .Valid.Should().BeTrue();
    }

    [Theory]
    [InlineData(-61)]
    [InlineData(-3600)]
    [InlineData(61)]
    public void Linear_ATimestampMoreThanAMinuteAway_IsRefused_EvenWhenSigned(int seconds)
    {
        var body = LinearBody(Now.AddSeconds(seconds));
        new LinearHookVerifier().Verify(Request(new() { ["Linear-Signature"] = Hex(body, LinearSecret) }, body), LinearSecretBytes)
            .Should().Be(HookVerdict.Invalid);
    }

    [Theory]
    [InlineData("""{"action":"update","type":"Issue"}""")]
    [InlineData("""{"webhookTimestamp":"1796731200000"}""")]
    [InlineData("""{"webhookTimestamp":1796731200000.5}""")]
    [InlineData("""{"webhookTimestamp":-1}""")]
    [InlineData("""{"webhookTimestamp":99999999999999999999}""")]
    [InlineData("""[{"webhookTimestamp":1796731200000}]""")]
    [InlineData("""{"data":{"webhookTimestamp":1796731200000}}""")]
    [InlineData("not json")]
    [InlineData("")]
    public void Linear_ABodyWithoutAUsableTimestamp_IsRefused_WithoutThrowing(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        new LinearHookVerifier().Verify(Request(new() { ["Linear-Signature"] = Hex(body, LinearSecret) }, body), LinearSecretBytes)
            .Should().Be(HookVerdict.Invalid);
    }

    [Fact]
    public void Linear_ADeeplyNestedBody_IsRefused_WithoutThrowing()
    {
        var body = Encoding.UTF8.GetBytes(new string('[', 10_000) + new string(']', 10_000));
        new LinearHookVerifier().Verify(Request(new() { ["Linear-Signature"] = Hex(body, LinearSecret) }, body), LinearSecretBytes)
            .Should().Be(HookVerdict.Invalid);
    }

    [Fact]
    public void Linear_AChangedBody_AnotherSecret_OrAMissingSignature_IsRefused()
    {
        var verifier = new LinearHookVerifier();
        var body = LinearBody(Now);
        var changed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(body).Replace("ENG-7", "ENG-8"));

        verifier.Verify(Request(new() { ["Linear-Signature"] = Hex(body, LinearSecret) }, changed), LinearSecretBytes).Valid.Should().BeFalse();
        verifier.Verify(Request(new() { ["Linear-Signature"] = Hex(body, "another") }, body), LinearSecretBytes).Valid.Should().BeFalse();
        verifier.Verify(Request(new(), body), LinearSecretBytes).Valid.Should().BeFalse();
        verifier.Verify(Request(new() { ["Linear-Signature"] = "sha256=" + Hex(body, LinearSecret) }, body), LinearSecretBytes)
            .Valid.Should().BeFalse("Linear's signature has no prefix");
    }

    [Fact]
    public void Linear_OtherModesProofs_AreRefused()
    {
        var verifier = new LinearHookVerifier();
        var body = LinearBody(Now);

        verifier.Verify(Request(new() { ["X-Hub-Signature"] = "sha256=" + Hex(body, LinearSecret) }, body), LinearSecretBytes).Valid.Should().BeFalse();
        verifier.Verify(Request(new() { ["Authorization"] = "Bearer " + LinearSecret }, body), LinearSecretBytes).Valid.Should().BeFalse();
        verifier.Verify(Request(new() { ["Linear-Signature"] = Hex(body, LinearSecret) }, body, pathToken: LinearSecret), LinearSecretBytes)
            .Valid.Should().BeFalse();
    }
}
