using System.Text;
using System.Text.Json;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>
/// SES's email receiving notification from an SNS action (the <c>ses</c> format): the raw message in <c>content</c>
/// (UTF-8 text, or base64 when the action's encoding is Base64), the envelope recipients, and SES's spam and virus
/// verdicts. A notification without <c>content</c> (an S3 action's) can't be read.
/// </summary>
public sealed record SesNotification(ReadOnlyMemory<byte> Content, IReadOnlyList<string> Recipients, bool Spam)
{
    /// <summary>Throws <see cref="InboundMailFormatException"/> when <paramref name="json"/> isn't one with content.</summary>
    public static SesNotification Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                throw new InboundMailFormatException("The SES notification has no content (only the SNS action sends the message).");

            var receipt = root.TryGetProperty("receipt", out var r) && r.ValueKind == JsonValueKind.Object ? r : default;
            var recipients = new List<string>();
            if (receipt.ValueKind == JsonValueKind.Object && receipt.TryGetProperty("recipients", out var list) && list.ValueKind == JsonValueKind.Array)
                recipients.AddRange(list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
            if (root.TryGetProperty("mail", out var mail) && mail.ValueKind == JsonValueKind.Object
                && mail.TryGetProperty("destination", out var destination) && destination.ValueKind == JsonValueKind.Array)
                recipients.AddRange(destination.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));

            var spam = Failed(receipt, "spamVerdict") || Failed(receipt, "virusVerdict");
            var base64 = receipt.ValueKind == JsonValueKind.Object && receipt.TryGetProperty("action", out var action)
                && action.ValueKind == JsonValueKind.Object && action.TryGetProperty("encoding", out var encoding)
                && encoding.ValueKind == JsonValueKind.String
                && encoding.GetString()!.Replace("-", "").Equals("base64", StringComparison.OrdinalIgnoreCase);
            return new SesNotification(Bytes(content.GetString()!, base64), recipients, spam);
        }
        catch (JsonException ex)
        {
            throw new InboundMailFormatException("The SES notification isn't JSON.", ex);
        }
    }

    /// <summary>
    /// The raw message. Base64 when the action says so, or when the content has no line break at all (a raw message
    /// always has one after its headers) and decodes as base64.
    /// </summary>
    private static ReadOnlyMemory<byte> Bytes(string content, bool base64)
    {
        if (base64 || (content.IndexOfAny(['\r', '\n']) < 0 && content.Length > 0))
        {
            try
            {
                return Convert.FromBase64String(content);
            }
            catch (FormatException) when (!base64)
            {
                // Not base64 after all.
            }
            catch (FormatException ex)
            {
                throw new InboundMailFormatException("The SES notification's content isn't base64.", ex);
            }
        }
        return Encoding.UTF8.GetBytes(content);
    }

    private static bool Failed(JsonElement receipt, string verdict) =>
        receipt.ValueKind == JsonValueKind.Object && receipt.TryGetProperty(verdict, out var value)
        && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("status", out var status)
        && status.ValueKind == JsonValueKind.String && status.GetString() == "FAIL";
}
