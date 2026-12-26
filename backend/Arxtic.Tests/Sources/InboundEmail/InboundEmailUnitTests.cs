using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Infrastructure.Connectors.InboundEmail;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arxtic.Tests.Sources.InboundEmail;

/// <summary>
/// The pieces of inbound email on their own (CONTRACTS C40): its settings and their startup checks, the address
/// template, a source's settings, each format's proof, SNS's signature (against fixtures signed independently, by
/// <c>fixtures/mail/ses/generate.mjs</c>), SES's notification, the SNS host pin and fetches, and stored text.
/// </summary>
public sealed class InboundEmailUnitTests
{
    private static readonly string Ses = Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "mail", "ses");
    /// <summary>When the SES fixtures were signed (their certificate is valid from then).</summary>
    private static readonly DateTimeOffset FixtureTime = DateTimeOffset.Parse(
        JsonDocument.Parse(File.ReadAllText(Path.Combine(Ses, "notification.json"))).RootElement.GetProperty("Timestamp").GetString()!,
        System.Globalization.CultureInfo.InvariantCulture);

    // ---- Settings ----

    private static IEnumerable<string> Problems(InboundEmailOptions options)
    {
        var result = new InboundEmailOptionsValidator().Validate(null, options);
        return result.Failed ? result.Failures : [];
    }

    [Fact]
    public void Settings_AreOffByDefault_AndValid()
    {
        var options = new InboundEmailOptions();
        options.Enabled.Should().BeFalse();
        Problems(options).Should().BeEmpty();
        // Settings without a format are ignored, not refused: empty values count as unset.
        Problems(new InboundEmailOptions { Format = "", AddressTemplate = "nonsense", Secret = "" }).Should().BeEmpty();
    }

    [Theory]
    [InlineData("postmark", "{token}@in.example.org", "a-postmark-secret-0123", null, null, true)]
    [InlineData("MIME", "arxtic+{token}@example.org", "a-mime-secret-012345678", null, null, true)]
    [InlineData("mailgun", "{token}@in.example.org", null, "key-0123", null, true)]
    [InlineData("ses", "{token}@in.example.org", null, null, "arn:aws:sns:us-east-1:123456789012:arxtic-inbound", true)]
    [InlineData("ses", "{token}@in.example.org", null, null, "arn:aws-us-gov:sns:us-gov-west-1:123456789012:arxtic", true)]
    [InlineData("ses", "{token}@in.example.org", null, null, "arn:aws-cn:sns:cn-north-1:123456789012:arxtic", false)]
    [InlineData("postmark", "{token}@in.example.org", null, null, null, false)]
    [InlineData("postmark", "{token}@in.example.org", "short", null, null, false)]
    [InlineData("mime", null, "a-mime-secret-012345678", null, null, false)]
    [InlineData("mailgun", "{token}@in.example.org", "a-secret-but-not-a-key", null, null, false)]
    [InlineData("ses", "{token}@in.example.org", null, null, null, false)]
    [InlineData("ses", "{token}@in.example.org", null, null, "arn:aws:sqs:us-east-1:123456789012:queue", false)]
    [InlineData("smtp", "{token}@in.example.org", "a-mime-secret-012345678", null, null, false)]
    public void AFormat_NeedsEverythingItUses(string format, string? template, string? secret, string? key, string? topic, bool valid)
    {
        var options = new InboundEmailOptions { Format = format, AddressTemplate = template, Secret = secret, MailgunSigningKey = key, SnsTopicArn = topic };
        Problems(options).Should().HaveCount(valid ? 0 : 1);
        if (valid)
            options.Enabled.Should().BeTrue();
    }

    [Fact]
    public void Limits_AreChecked()
    {
        Problems(new InboundEmailOptions { MaxMessageBytes = 1024, MaxAttachmentBytes = 1024 }).Should().ContainSingle();
        Problems(new InboundEmailOptions { MaxMessageBytes = 26 * 1024 * 1024 }).Should().ContainSingle();
        Problems(new InboundEmailOptions { MaxAttachments = 21 }).Should().ContainSingle();
        Problems(new InboundEmailOptions { MaxAttachmentBytes = 11 * 1024 * 1024 }).Should().ContainSingle("larger than the message");
        Problems(new InboundEmailOptions { MaxMessagesPerSource = 0 }).Should().ContainSingle();
        Problems(new InboundEmailOptions { MaxMessagesPerSourcePerDay = 0 }).Should().ContainSingle();
    }

    // ---- The address template ----

    [Theory]
    [InlineData("{token}@in.example.org", null)]
    [InlineData("arxtic+{token}@example.org", null)]
    [InlineData("in.{token}.x@mail.example.org", null)]
    [InlineData("{token}{token}@in.example.org", "exactly once")]
    [InlineData("arxtic@{token}.example.org", "exactly once")]
    [InlineData("arxtic@example.org", "exactly once")]
    [InlineData("{token}", "one @")]
    [InlineData("a@b@{token}", "one @")]
    [InlineData("{token}@localhost", "domain")]
    [InlineData("{token}@in..example.org", "domain")]
    [InlineData("a b+{token}@example.org", "letters")]
    [InlineData("a-very-long-prefix-that-goes-on-and-on-and-on-{token}@example.org", "64")]
    public void ATemplate_HoldsTheTokenOnce_InTheLocalPart(string template, string? problem)
    {
        if (problem is null)
            InboundAddressTemplate.Problem(template).Should().BeNull();
        else
            InboundAddressTemplate.Problem(template).Should().Contain(problem);
    }

    [Fact]
    public void ATemplate_BuildsAddresses_AndFindsTheirTokens_CaseInsensitively()
    {
        var plus = InboundAddressTemplate.Parse("Arxtic+{token}@Example.org");
        var token = InboundAddressTemplate.NewToken();

        token.Should().MatchRegex("^[a-z2-7]{20}$");
        InboundAddressTemplate.NewToken().Should().NotBe(token);
        plus.Address(token).Should().Be($"arxtic+{token}@example.org");
        plus.TokenOf($"ARXTIC+{token.ToUpperInvariant()}@EXAMPLE.ORG").Should().Be(token);
        plus.TokenOf($"<arxtic+{token}@example.org>").Should().Be(token);
        plus.TokenOf($"arxtic+{token}@other.example.org").Should().BeNull();
        plus.TokenOf($"arxtic-{token}@example.org").Should().BeNull();
        plus.TokenOf($"arxtic+{token}x@example.org").Should().BeNull();
        plus.TokenOf("arxtic+abcdefghijklmnopqrs1@example.org").Should().BeNull("1 isn't base32");
        plus.TokenOf(null).Should().BeNull();
        InboundAddressTemplate.Hash(token).Should().MatchRegex("^[0-9a-f]{64}$");
    }

    // ---- A source's settings ----

    [Fact]
    public void SourceSettings_HaveDefaults_AndRefuseWhatIsWrong()
    {
        InboundEmailSettings.TryParse(null, out _).Should().Be(InboundEmailSettings.Default);
        InboundEmailSettings.TryParse("{}", out _)!.Should().BeEquivalentTo(new { WindowDays = 30, MaxMessages = 50, Attachments = true });
        var parsed = InboundEmailSettings.TryParse(
            """{"allowedSenders":["Alice@Example.org","@example.net","alice@example.org"],"windowDays":"7","maxMessages":200,"attachments":false}""", out _)!;
        parsed.AllowedSenders.Should().Equal("alice@example.org", "@example.net");
        parsed.Should().BeEquivalentTo(new { WindowDays = 7, MaxMessages = 200, Attachments = false });

        foreach (var bad in new[]
                 {
                     "[]", "not json", """{"allowedSenders":"alice@example.org"}""", """{"allowedSenders":["alice"]}""",
                     """{"allowedSenders":["a@b@c.org"]}""", """{"allowedSenders":["Alice <alice@example.org>"]}""",
                     """{"allowedSenders":["@localhost"]}""", """{"windowDays":0}""", """{"windowDays":366}""", """{"maxMessages":201}""",
                     """{"attachments":"yes"}""",
                     JsonSerializer.Serialize(new { allowedSenders = Enumerable.Range(0, 51).Select(i => $"user{i}@example.org") })
                 })
        {
            InboundEmailSettings.TryParse(bad, out var problem).Should().BeNull(bad);
            problem.Should().NotBeNullOrEmpty();
        }
    }

    [Fact]
    public void AllowedSenders_MatchAnAddressOrItsDomain()
    {
        var settings = InboundEmailSettings.TryParse("""{"allowedSenders":["alice@example.org","@example.net"]}""", out _)!;

        settings.Allows("ALICE@example.org").Should().BeTrue();
        settings.Allows("bob@example.net").Should().BeTrue();
        settings.Allows("bob@example.org").Should().BeFalse();
        settings.Allows("bob@sub.example.net").Should().BeFalse("a domain is that domain only");
        settings.Allows(null).Should().BeFalse();
        InboundEmailSettings.Default.Allows(null).Should().BeTrue("no list: anyone");
    }

    // ---- Proofs ----

    private static Dictionary<string, string> Headers(params (string, string)[] headers) =>
        headers.ToDictionary(h => h.Item1, h => h.Item2, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Postmark_TakesBasicAuthWithTheSecretAsPassword_AnyUser()
    {
        const string secret = "postmark-secret-0123456789";
        string Basic(string credentials) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials));

        InboundEmailAuth.Basic(Headers(("Authorization", Basic($"postmark:{secret}"))), secret).Should().BeTrue();
        InboundEmailAuth.Basic(Headers(("authorization", Basic($":{secret}"))), secret).Should().BeTrue();
        InboundEmailAuth.Basic(Headers(("Authorization", Basic("postmark:wrong"))), secret).Should().BeFalse();
        InboundEmailAuth.Basic(Headers(("Authorization", Basic(secret))), secret).Should().BeFalse("no colon, no password");
        InboundEmailAuth.Basic(Headers(("Authorization", "Basic not-base64!")), secret).Should().BeFalse();
        InboundEmailAuth.Basic(Headers(("Authorization", $"Bearer {secret}")), secret).Should().BeFalse();
        InboundEmailAuth.Basic(Headers(), secret).Should().BeFalse();
        InboundEmailAuth.Basic(Headers(("Authorization", Basic("x:"))), "").Should().BeFalse("an unset secret never matches");
    }

    [Fact]
    public void Mime_TakesTheBearerSecret()
    {
        InboundEmailAuth.Bearer(Headers(("Authorization", "Bearer s3cret-s3cret-s3cret")), "s3cret-s3cret-s3cret").Should().BeTrue();
        InboundEmailAuth.Bearer(Headers(("Authorization", "bearer  s3cret-s3cret-s3cret ")), "s3cret-s3cret-s3cret").Should().BeTrue();
        InboundEmailAuth.Bearer(Headers(("Authorization", "Bearer s3cret")), "s3cret-s3cret-s3cret").Should().BeFalse();
        InboundEmailAuth.Bearer(Headers(("Authorization", "Basic czNjcmV0")), "s3cret-s3cret-s3cret").Should().BeFalse();
        InboundEmailAuth.Bearer(Headers(("Authorization", "Bearer ")), null).Should().BeFalse();
    }

    public static Dictionary<string, string> MailgunFields(string key, long timestamp, string token, string? signature = null) => new()
    {
        ["timestamp"] = timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["token"] = token,
        ["signature"] = signature ?? Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"{timestamp}{token}")))
    };

    [Fact]
    public void Mailgun_ChecksTheSignature_AndAFreshTimestamp()
    {
        var now = FixtureTime;
        var ts = now.ToUnixTimeSeconds();

        InboundEmailAuth.Mailgun(MailgunFields("key", ts, "tok"), "key", now).Should().Be("tok");
        InboundEmailAuth.Mailgun(MailgunFields("key", ts - 299, "tok"), "key", now).Should().Be("tok");
        InboundEmailAuth.Mailgun(MailgunFields("key", ts - 301, "tok"), "key", now).Should().BeNull("stale");
        InboundEmailAuth.Mailgun(MailgunFields("key", ts + 301, "tok"), "key", now).Should().BeNull("from the future");
        InboundEmailAuth.Mailgun(MailgunFields("other", ts, "tok"), "key", now).Should().BeNull("another key");
        InboundEmailAuth.Mailgun(MailgunFields("key", ts, "tok", new string('0', 64)), "key", now).Should().BeNull();
        InboundEmailAuth.Mailgun(MailgunFields("key", ts, "tok", "zz"), "key", now).Should().BeNull();
        InboundEmailAuth.Mailgun(MailgunFields("key", ts, ""), "key", now).Should().BeNull("a token is required");
        InboundEmailAuth.Mailgun(MailgunFields("key", ts, new string('t', 201)), "key", now).Should().BeNull();
        InboundEmailAuth.Mailgun(MailgunFields("", ts, "tok"), "", now).Should().BeNull("no key, no proof");
        InboundEmailAuth.Mailgun(new Dictionary<string, string> { ["timestamp"] = "x" }, "key", now).Should().BeNull();
    }

    // ---- SNS ----

    private static SnsMessage Fixture(string name) => SnsMessage.TryParse(File.ReadAllBytes(Path.Combine(Ses, name)))!;

    private static X509Certificate2 FixtureCertificate() => X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(Ses, "signing-cert.crt")));

    [Theory]
    [InlineData("notification.json")]
    [InlineData("notification-no-subject.json")]
    [InlineData("notification-base64.json")]
    [InlineData("notification-spam.json")]
    [InlineData("subscription-confirmation.json")]
    public void SnsMessages_SignedIndependently_Verify(string file)
    {
        using var certificate = FixtureCertificate();
        var message = Fixture(file);

        message.IsSignedBy(certificate, FixtureTime).Should().BeTrue();
        message.IsFresh(FixtureTime.AddMinutes(59)).Should().BeTrue();
        message.IsFresh(FixtureTime.AddMinutes(61)).Should().BeFalse();
    }

    [Fact]
    public void AChangedSnsMessage_OrAnotherKey_OrVersion1_DoesNotVerify()
    {
        using var certificate = FixtureCertificate();
        var message = Fixture("notification.json");
        using var otherKey = RSA.Create(2048);
        using var other = new CertificateRequest("CN=other", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(FixtureTime.AddDays(-1), FixtureTime.AddDays(1));

        (message with { Message = message.Message.Replace("12%", "99%") }).IsSignedBy(certificate, FixtureTime).Should().BeFalse();
        (message with { Subject = null }).IsSignedBy(certificate, FixtureTime).Should().BeFalse("the subject is signed when present");
        (message with { TopicArn = message.TopicArn + "x" }).IsSignedBy(certificate, FixtureTime).Should().BeFalse();
        (message with { SignatureVersion = "1" }).IsSignedBy(certificate, FixtureTime).Should().BeFalse();
        (message with { Signature = "not base64!" }).IsSignedBy(certificate, FixtureTime).Should().BeFalse();
        message.IsSignedBy(other, FixtureTime).Should().BeFalse();
        message.IsSignedBy(other, FixtureTime.AddDays(3)).Should().BeFalse("an expired certificate");
    }

    [Fact]
    public void NotAnSnsMessage_IsNull()
    {
        SnsMessage.TryParse("not json"u8).Should().BeNull();
        SnsMessage.TryParse("[]"u8).Should().BeNull();
        SnsMessage.TryParse("""{"Type":"Notification"}"""u8).Should().BeNull();
        SnsMessage.TryParse("""{"Type":"Other","MessageId":"1","TopicArn":"t","Timestamp":"x","Signature":"s","SigningCertURL":"u"}"""u8).Should().BeNull();
    }

    [Fact]
    public void SesNotifications_GiveTheRawMessage_TheEnvelope_AndTheVerdicts()
    {
        var plain = SesNotification.Parse(Fixture("notification.json").Message);
        var base64 = SesNotification.Parse(Fixture("notification-base64.json").Message);
        var spam = SesNotification.Parse(Fixture("notification-spam.json").Message);

        Encoding.UTF8.GetString(plain.Content.Span).Should().StartWith("From: \"Ada Lovelace\"").And.Contain("Revenue grew 12%");
        base64.Content.ToArray().Should().Equal(plain.Content.ToArray());
        plain.Recipients.Should().Contain("abcdefghijklmnopqrst@in.example.org");
        plain.Spam.Should().BeFalse();
        spam.Spam.Should().BeTrue();
        SesNotification.Parse("""{"notificationType":"Received","receipt":{"virusVerdict":{"status":"FAIL"}},"content":"From: a@b.org\r\n\r\nx"}""")
            .Spam.Should().BeTrue();

        var s3 = () => SesNotification.Parse("""{"notificationType":"Received","receipt":{"action":{"type":"S3"}}}""");
        s3.Should().Throw<InboundMailFormatException>();
        var notJson = () => SesNotification.Parse("nope");
        notJson.Should().Throw<InboundMailFormatException>();
    }

    [Theory]
    [InlineData("https://sns.us-east-1.amazonaws.com/SimpleNotificationService-abc.pem", true)]
    [InlineData("https://sns.eu-central-1.amazonaws.com/?Action=ConfirmSubscription&Token=x", true)]
    [InlineData("https://SNS.US-EAST-1.AMAZONAWS.COM/cert.pem", true)]
    [InlineData("http://sns.us-east-1.amazonaws.com/cert.pem", false)]
    [InlineData("https://sns.us-east-1.amazonaws.com:8443/cert.pem", false)]
    [InlineData("https://user:pass@sns.us-east-1.amazonaws.com/cert.pem", false)]
    [InlineData("https://sns.us-east-1.amazonaws.com.evil.example.net/cert.pem", false)]
    [InlineData("https://evil.example.net/sns.us-east-1.amazonaws.com/cert.pem", false)]
    [InlineData("https://sqs.us-east-1.amazonaws.com/cert.pem", false)]
    [InlineData("https://sns.amazonaws.com/cert.pem", false)]
    [InlineData("https://s3.amazonaws.com/sns.us-east-1.amazonaws.com/cert.pem", false)]
    [InlineData("not a url", false)]
    public void OnlySnsHosts_AreFetched(string url, bool allowed)
    {
        (SnsHosts.Parse(url) is not null).Should().Be(allowed);
    }

    private const string UsEast1Topic = "arn:aws:sns:us-east-1:123456789012:arxtic-inbound";

    [Theory]
    [InlineData("https://sns.us-east-1.amazonaws.com/SimpleNotificationService-9c6465fa7f48f5cacd23014631ec1136.pem", UsEast1Topic, true)]
    [InlineData("https://SNS.US-EAST-1.AMAZONAWS.COM/SimpleNotificationService-abc.pem", "arn:aws:sns:US-EAST-1:123456789012:t", true)]
    [InlineData("https://sns.us-gov-west-1.amazonaws.com/SimpleNotificationService-abc.pem", "arn:aws-us-gov:sns:us-gov-west-1:123456789012:t", true)]
    [InlineData("https://sns.eu-west-1.amazonaws.com/SimpleNotificationService-abc.pem", UsEast1Topic, false)]
    [InlineData("https://sns.us-east-1.amazonaws.com/cert.pem", UsEast1Topic, false)]
    [InlineData("https://sns.us-east-1.amazonaws.com/SimpleNotificationService-abc.pem?Action=x", UsEast1Topic, false)]
    [InlineData("https://sns.us-east-1.amazonaws.com/SimpleNotificationService-abc.pem#x", UsEast1Topic, false)]
    [InlineData("https://sns.us-east-1.amazonaws.com/x/SimpleNotificationService-abc.pem", UsEast1Topic, false)]
    [InlineData("https://sns.us-east-1.amazonaws.com/SimpleNotificationService-a.b.pem", UsEast1Topic, false)]
    [InlineData("https://sns.us-east-1.amazonaws.com/?Action=ConfirmSubscription", UsEast1Topic, false)]
    [InlineData("https://sns.us-east-1.amazonaws.com/SimpleNotificationService-abc.pem", "not-an-arn", false)]
    [InlineData("http://sns.us-east-1.amazonaws.com/SimpleNotificationService-abc.pem", UsEast1Topic, false)]
    public void TheCertificateUrl_IsSnssCertificateFile_InTheTopicsRegion(string url, string topic, bool allowed)
    {
        (SnsHosts.ParseCertificateUrl(url, topic) is not null).Should().Be(allowed);
    }

    [Fact]
    public void TheSubscribeUrl_IsInTheTopicsRegion()
    {
        SnsHosts.ParseInRegion("https://sns.us-east-1.amazonaws.com/?Action=ConfirmSubscription&Token=t", UsEast1Topic).Should().NotBeNull();
        SnsHosts.ParseInRegion("https://sns.eu-west-1.amazonaws.com/?Action=ConfirmSubscription&Token=t", UsEast1Topic).Should().BeNull();
        SnsHosts.TopicRegion("arn:aws:sns:eu-central-1:123456789012:topic").Should().Be("eu-central-1");
        SnsHosts.TopicRegion("arn:aws:sqs:eu-central-1:123456789012:queue").Should().BeNull();
    }

    [Fact]
    public async Task TheSnsClient_TakesOnlyABodyOfCertificates()
    {
        var pem = File.ReadAllText(Path.Combine(Ses, "signing-cert.crt")).Trim();
        using var key = RSA.Create(2048);
        var bodies = new Dictionary<string, string>
        {
            ["/one.pem"] = "\n" + pem + "\n",
            ["/two.pem"] = pem + "\n" + pem,
            ["/prefixed.pem"] = "<html>" + pem,
            ["/with-key.pem"] = pem + "\n" + key.ExportPkcs8PrivateKeyPem()
        };
        var handler = new FakeHttpMessageHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(bodies[request.RequestUri!.AbsolutePath])
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var client = new SnsClient(TestOutbound.On(handler), cache, NullLogger<SnsClient>.Instance);

        using (var one = await client.GetCertificateAsync(new Uri("https://sns.us-east-1.amazonaws.com/one.pem"), default))
            one.Should().NotBeNull();
        using (var two = await client.GetCertificateAsync(new Uri("https://sns.us-east-1.amazonaws.com/two.pem"), default))
            two.Should().NotBeNull("a chain is certificates only; the first is used");
        foreach (var path in new[] { "/prefixed.pem", "/with-key.pem" })
            (await client.GetCertificateAsync(new Uri("https://sns.us-east-1.amazonaws.com" + path), default)).Should().BeNull(path);
    }

    [Fact]
    public async Task TheSnsClient_FetchesTheCertificateOnce_AndRefusesARedirectOffSns()
    {
        var pem = File.ReadAllText(Path.Combine(Ses, "signing-cert.crt"));
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.Host == "sns.us-east-1.amazonaws.com" && request.RequestUri.AbsolutePath == "/moved.pem"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.example.net/cert.pem") } }
            : request.RequestUri.AbsolutePath == "/missing.pem"
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(pem) });
        var http = TestOutbound.On(handler);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var client = new SnsClient(http, cache, NullLogger<SnsClient>.Instance);

        using (var first = await client.GetCertificateAsync(new Uri("https://sns.us-east-1.amazonaws.com/a.pem"), default))
            first!.Subject.Should().Contain("Arxtic test certificate");
        using (var second = await client.GetCertificateAsync(new Uri("https://sns.us-east-1.amazonaws.com/a.pem"), default))
            second.Should().NotBeNull();
        handler.Requests.Should().ContainSingle("cached for a day");

        (await client.GetCertificateAsync(new Uri("https://sns.us-east-1.amazonaws.com/moved.pem"), default)).Should().BeNull();
        handler.Requests.Select(r => r.RequestUri!.Host).Should().Contain("evil.example.net", "it followed, then refused what it got");
        (await client.GetCertificateAsync(new Uri("https://sns.us-east-1.amazonaws.com/missing.pem"), default)).Should().BeNull();
        var before = handler.Requests.Count;
        (await client.GetCertificateAsync(new Uri("https://evil.example.net/cert.pem"), default)).Should().BeNull();
        (await client.ConfirmSubscriptionAsync(new Uri("https://evil.example.net/?Action=ConfirmSubscription"), default)).Should().BeFalse();
        handler.Requests.Should().HaveCount(before, "a URL off SNS is never fetched");

        (await client.ConfirmSubscriptionAsync(new Uri("https://sns.us-east-1.amazonaws.com/?Action=ConfirmSubscription&Token=t"), default)).Should().BeTrue();
        (await client.ConfirmSubscriptionAsync(new Uri("https://sns.us-east-1.amazonaws.com/missing.pem"), default)).Should().BeFalse();
    }

    // ---- Stored text ----

    [Fact]
    public void StoredText_LosesNulControlsAndLoneSurrogates_AndNamesStayOnOneLine()
    {
        InboundText.Clean("a\0b\u0007c\r\nd\te\ud800f\udc00g😀").Should().Be("abc\nd\tefg😀");
        InboundText.Line(" Line\r\none\t two \n").Should().Be("Line one two");
        InboundMessageBuilder.DisplayName("\"Ada\r\nLovelace\"").Should().Be("Ada Lovelace");
        InboundMessageBuilder.DisplayName("ceo@example.com").Should().BeNull();
        InboundMessageBuilder.DisplayName("  ").Should().BeNull();
        InboundMessageBuilder.AttachmentName("..\\..\\boot.ini").Should().Be("boot.ini");
        InboundMessageBuilder.AttachmentName("").Should().Be("attachment");
        InboundMessageBuilder.AttachmentName(".hidden").Should().Be("hidden");
        InboundMessageBuilder.AttachmentName(new string('n', 300) + ".txt").Should().HaveLength(200).And.EndWith(".txt");
        InboundMessageBuilder.Cut("ab😀cd", 4, "…").Should().Be("ab…", "a surrogate pair is never split");
        InboundMessageBuilder.Cut("ab😀cd", 5, "…").Should().Be("ab😀…");
        InboundText.Decode("José"u8.ToArray(), "no-such-charset").Should().Be("José");
        InboundText.Decode("plain"u8.ToArray(), "utf-7").Should().Be("plain");
        var emoji = "😀";
        InboundMessageBuilder.DisplayName(new string('n', 199) + emoji).Should().HaveLength(199, "a pair that doesn't fit is left out whole");
        InboundMessageBuilder.AttachmentName(new string('n', 195) + emoji + ".txt").Should().Be(new string('n', 195) + ".txt",
            "a long name keeps its extension, and a pair that doesn't fit is left out whole");
    }

    [Fact]
    public void TheMessageIdHash_IgnoresAngleBrackets()
    {
        InboundMessageBuilder.MessageIdHash("<a@b>", "x").Should().Be(InboundMessageBuilder.MessageIdHash("a@b", "y"));
        InboundMessageBuilder.MessageIdHash(null, "body").Should().Be(InboundMessageBuilder.MessageIdHash(" ", "body"));
        InboundMessageBuilder.MessageIdHash(null, "body").Should().NotBe(InboundMessageBuilder.MessageIdHash(null, "other"));
    }
}
