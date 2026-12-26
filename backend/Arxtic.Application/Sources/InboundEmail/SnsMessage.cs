using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>
/// An Amazon SNS HTTP message (the <c>ses</c> format, CONTRACTS C40.2): a <c>Notification</c> carrying SES's
/// notification, or a <c>SubscriptionConfirmation</c> or <c>UnsubscribeConfirmation</c>. Signed with SignatureVersion 2
/// (SHA256withRSA) by the certificate at <see cref="SigningCertUrl"/>, over the string SNS's documentation gives.
/// </summary>
public sealed record SnsMessage(
    string Type,
    string MessageId,
    string TopicArn,
    string? Subject,
    string Message,
    string Timestamp,
    string SignatureVersion,
    string Signature,
    string SigningCertUrl,
    string? SubscribeUrl,
    string? Token)
{
    public const string Notification = "Notification";
    public const string SubscriptionConfirmation = "SubscriptionConfirmation";
    public const string UnsubscribeConfirmation = "UnsubscribeConfirmation";

    /// <summary>How far an SNS message's <c>Timestamp</c> may be from now.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    /// <summary>The message, or null when <paramref name="body"/> isn't one (not JSON, or a field missing).</summary>
    public static SnsMessage? TryParse(ReadOnlySpan<byte> body)
    {
        try
        {
            var reader = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = 8 });
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            string? Text(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

            var type = Text("Type");
            if (type is not (Notification or SubscriptionConfirmation or UnsubscribeConfirmation))
                return null;
            var message = new SnsMessage(
                type,
                Text("MessageId") ?? string.Empty,
                Text("TopicArn") ?? string.Empty,
                Text("Subject"),
                Text("Message") ?? string.Empty,
                Text("Timestamp") ?? string.Empty,
                Text("SignatureVersion") ?? string.Empty,
                Text("Signature") ?? string.Empty,
                Text("SigningCertURL") ?? string.Empty,
                Text("SubscribeURL"),
                Text("Token"));
            return message.MessageId.Length is 0 or > 200 || message.TopicArn.Length == 0 || message.Timestamp.Length == 0
                   || message.Signature.Length == 0 || message.SigningCertUrl.Length == 0
                ? null
                : message;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether <see cref="Timestamp"/> is an ISO 8601 time within <see cref="Window"/> of <paramref name="now"/>.</summary>
    public bool IsFresh(DateTimeOffset now) =>
        DateTimeOffset.TryParse(Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var sent)
        && (now - sent).Duration() <= Window;

    /// <summary>
    /// The string SNS signs: name and value lines, in byte order of the names. A notification's: Message, MessageId,
    /// Subject (only when it has one), Timestamp, TopicArn, Type. A confirmation's: Message, MessageId, SubscribeURL,
    /// Timestamp, Token, TopicArn, Type.
    /// </summary>
    public string StringToSign()
    {
        var builder = new StringBuilder();
        void Add(string name, string? value) => builder.Append(name).Append('\n').Append(value).Append('\n');
        Add("Message", Message);
        Add("MessageId", MessageId);
        if (Type == Notification)
        {
            if (Subject is not null)
                Add("Subject", Subject);
            Add("Timestamp", Timestamp);
        }
        else
        {
            Add("SubscribeURL", SubscribeUrl);
            Add("Timestamp", Timestamp);
            Add("Token", Token);
        }
        Add("TopicArn", TopicArn);
        Add("Type", Type);
        return builder.ToString();
    }

    /// <summary>Whether the message is SignatureVersion 2 and signed by <paramref name="certificate"/>'s key. Never throws.</summary>
    public bool IsSignedBy(X509Certificate2 certificate, DateTimeOffset now)
    {
        if (SignatureVersion != "2" || now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            return false;
        try
        {
            using var key = certificate.GetRSAPublicKey();
            return key is not null && key.VerifyData(
                Encoding.UTF8.GetBytes(StringToSign()), Convert.FromBase64String(Signature),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }
}

/// <summary>
/// The only URLs the <c>ses</c> format fetches (CONTRACTS C40.2): <c>https://sns.&lt;region&gt;.amazonaws.com/…</c> on
/// the default port, with no user information. A message's <c>SigningCertURL</c> and <c>SubscribeURL</c> must match
/// before anything is fetched, and so must the URL the fetch ends at. The certificate's URL must also be SNS's
/// certificate file (<c>/SimpleNotificationService-&lt;id&gt;.pem</c>, nothing after it), and both must be in the
/// region of the configured topic.
/// </summary>
public static partial class SnsHosts
{
    [GeneratedRegex(@"^sns\.([a-z0-9-]{1,40})\.amazonaws\.com$")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"^/SimpleNotificationService-[0-9A-Za-z]{1,64}\.pem$")]
    private static partial Regex CertificatePathPattern();

    /// <summary>The URL, or null when it isn't one SNS's messages may name.</summary>
    public static Uri? Parse(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && IsAllowed(uri) ? uri : null;

    /// <summary>A <c>SubscribeURL</c>: <see cref="Parse"/>, on the host of <paramref name="topicArn"/>'s region.</summary>
    public static Uri? ParseInRegion(string? url, string topicArn) =>
        Parse(url) is { } uri && Region(uri) is { } region && region == TopicRegion(topicArn) ? uri : null;

    /// <summary>
    /// A <c>SigningCertURL</c>: <see cref="ParseInRegion"/>, whose path is SNS's certificate file, with no query or
    /// fragment.
    /// </summary>
    public static Uri? ParseCertificateUrl(string? url, string topicArn) =>
        ParseInRegion(url, topicArn) is { } uri && CertificatePathPattern().IsMatch(uri.AbsolutePath)
        && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
            ? uri
            : null;

    public static bool IsAllowed(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
        && HostPattern().IsMatch(uri.IdnHost.ToLowerInvariant());

    /// <summary>The region in an SNS host (<c>us-east-1</c> in <c>sns.us-east-1.amazonaws.com</c>).</summary>
    private static string? Region(Uri uri) =>
        HostPattern().Match(uri.IdnHost.ToLowerInvariant()) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>The region in a topic's ARN (<c>arn:aws:sns:&lt;region&gt;:&lt;account&gt;:&lt;name&gt;</c>), lower case; null when it has none.</summary>
    public static string? TopicRegion(string? topicArn) =>
        topicArn?.Trim().Split(':') is { Length: >= 6 } parts && parts[0] == "arn" && parts[2] == "sns" && parts[3].Length > 0
            ? parts[3].ToLowerInvariant()
            : null;
}

/// <summary>Fetches for the <c>ses</c> format, only ever to <see cref="SnsHosts"/> URLs, through the outbound guard.</summary>
public interface ISnsClient
{
    /// <summary>
    /// The signing certificate at <paramref name="url"/>, cached for a day; null when it can't be read, or the fetch
    /// ended on a URL <see cref="SnsHosts"/> refuses.
    /// </summary>
    Task<X509Certificate2?> GetCertificateAsync(Uri url, CancellationToken ct);

    /// <summary>Confirms a subscription by fetching its <c>SubscribeURL</c>; false when SNS didn't answer 2xx.</summary>
    Task<bool> ConfirmSubscriptionAsync(Uri subscribeUrl, CancellationToken ct);
}
