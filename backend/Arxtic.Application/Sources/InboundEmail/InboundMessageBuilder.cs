using System.Security.Cryptography;
using System.Text;
using Arxtic.Application.Connectors;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>
/// Turns a delivered message into what <c>inbound_messages</c> keeps (CONTRACTS C40.3 steps 4 and 5): the text body,
/// else the HTML as sanitized Markdown, cut at 100 KB with a marker; the sender's display name only; and attachments
/// as extracted text (plain text, Markdown, CSV, PDF, and forwarded messages), the rest by name, type and size. Nothing
/// the sender controls makes it fail: HTML or a PDF that can't be read leaves a note instead. Nothing is fetched.
/// </summary>
public sealed class InboundMessageBuilder(
    IInboundHtml html,
    IInboundMailParser parser,
    IDocumentParser documents,
    IOptions<InboundEmailOptions> options,
    ILogger<InboundMessageBuilder> logger)
{
    public const string BodyCutMarker = "\n\n[… the rest of this message was cut …]";
    public const string AttachmentCutMarker = "\n\n[… the rest of this attachment was cut …]";
    public const int MaxAttachmentNameChars = 200;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase) { ".txt", ".md" };

    /// <summary>What a source keeps of <paramref name="mail"/>; with <paramref name="readAttachments"/>, its attachments' text too.</summary>
    public async Task<InboundMessageContent> BuildAsync(InboundMail mail, bool readAttachments, int rawBytes, CancellationToken ct) =>
        await BuildAsync(mail, await BodyAsync(mail, ct), readAttachments, rawBytes, ct);

    /// <summary>The same, with the body <see cref="BodyAsync"/> already gave, so the HTML is converted once.</summary>
    public async Task<InboundMessageContent> BuildAsync(InboundMail mail, string body, bool readAttachments, int rawBytes, CancellationToken ct)
    {
        var attachments = readAttachments ? await AttachmentsAsync(mail, ct) : [];
        return new InboundMessageContent(
            MessageIdHash(mail.MessageId, body),
            DisplayName(mail.FromName),
            Cut(InboundText.Line(mail.Subject), InboundMessage.MaxSubjectChars, ""),
            mail.SentAt?.UtcDateTime,
            body,
            attachments,
            rawBytes);
    }

    /// <summary>SHA-256 hex of the Message-ID (without angle brackets), else of the body.</summary>
    public static string MessageIdHash(string? messageId, string body)
    {
        var id = MessageIdOf(messageId);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id ?? body)));
    }

    /// <summary>
    /// <see cref="MessageIdHash"/> when the message has a Message-ID, so a repeat is known before anything is
    /// converted; null when only the body can tell (then <see cref="BodyAsync"/> comes first).
    /// </summary>
    public static string? MessageIdHashOf(InboundMail mail) =>
        MessageIdOf(mail.MessageId) is { } id ? MessageIdHash(id, string.Empty) : null;

    private static string? MessageIdOf(string? messageId) =>
        messageId?.Trim().Trim('<', '>').Trim() is { Length: > 0 } id ? id : null;

    /// <summary>The display name, on one line, at most 200 characters; never an address (a name with an @ isn't kept).</summary>
    public static string? DisplayName(string? name)
    {
        var line = InboundText.Line(name).Trim('"', '\'', ' ');
        return line.Length == 0 || line.Contains('@') ? null : Cut(line, InboundMessage.MaxSenderNameChars, "").TrimEnd();
    }

    /// <summary>The body a source keeps: <see cref="RawBodyAsync"/>, cut at <see cref="InboundMessage.MaxBodyChars"/>.</summary>
    public async Task<string> BodyAsync(InboundMail mail, CancellationToken ct) =>
        Cut(await RawBodyAsync(mail, ct), InboundMessage.MaxBodyChars, BodyCutMarker);

    /// <summary><c>text/plain</c> when there is one, else the HTML as sanitized Markdown.</summary>
    private async Task<string> RawBodyAsync(InboundMail mail, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(mail.Text))
            return InboundText.Clean(mail.Text);
        if (string.IsNullOrWhiteSpace(mail.Html))
            return string.Empty;
        return await HtmlAsync(mail.Html, "message", ct);
    }

    /// <summary>The HTML as Markdown, or a note when it's past the converter's limits.</summary>
    private async Task<string> HtmlAsync(string value, string what, CancellationToken ct)
    {
        try
        {
            return InboundText.Clean(await html.ToMarkdownAsync(value, ct));
        }
        catch (Exception ex) when (ex is SourceReadException)
        {
            logger.LogInformation("An inbound {What}'s HTML wasn't read: {Error}", what, ex.Message);
            return $"[This {what}'s HTML is too large or too complex to read.]";
        }
    }

    private async Task<List<InboundAttachment>> AttachmentsAsync(InboundMail mail, CancellationToken ct)
    {
        var kept = new List<InboundAttachment>();
        foreach (var attachment in mail.Attachments.Take(options.Value.MaxAttachments))
        {
            var name = AttachmentName(attachment.Name);
            var type = InboundText.Line(attachment.ContentType).ToLowerInvariant();
            if (type.Length is 0 or > 100)
                type = "application/octet-stream";
            string? text = null;
            if (attachment.Content is { } content)
            {
                try
                {
                    text = await ReadAsync(name, type, content, attachment.Charset, ct);
                }
                catch (Exception ex) when (ex is not SourceBusyException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
                {
                    // Whatever the sender put in it, an attachment that can't be read is listed by name only.
                    logger.LogInformation("An inbound attachment wasn't read: {Error}", ex.GetType().Name);
                }
            }
            kept.Add(new InboundAttachment(name, type, Math.Max(0, attachment.Size),
                text is null ? null : Cut(text, InboundMessage.MaxAttachmentTextChars, AttachmentCutMarker)));
        }
        if (mail.Attachments.Count > kept.Count)
            logger.LogInformation("An inbound message had {Count} attachments; {Kept} are kept", mail.Attachments.Count, kept.Count);
        return kept;
    }

    /// <summary>The attachment's text: plain text and Markdown decoded, CSV as a table, a PDF parsed, a forwarded message read; else null.</summary>
    private async Task<string?> ReadAsync(string name, string type, ReadOnlyMemory<byte> content, string? charset, CancellationToken ct)
    {
        var extension = Path.GetExtension(name);
        if (TextExtensions.Contains(extension))
            return InboundText.Clean(InboundText.Decode(content.Span, charset));

        if (extension.Equals(".csv", StringComparison.OrdinalIgnoreCase))
            return TableText.FromCsv(InboundText.Clean(InboundText.Decode(content.Span, charset)));

        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            return await PdfAsync(content, ct);

        if (type == "message/rfc822" || extension.Equals(".eml", StringComparison.OrdinalIgnoreCase))
        {
            // A forwarded message: its text (one level only; its own attachments aren't read).
            try
            {
                var forwarded = parser.ParseMime(content, maxAttachmentBytes: 0);
                if (!string.IsNullOrWhiteSpace(forwarded.Text))
                    return InboundText.Clean(forwarded.Text);
                return string.IsNullOrWhiteSpace(forwarded.Html) ? string.Empty : await HtmlAsync(forwarded.Html, "forwarded message", ct);
            }
            catch (InboundMailFormatException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// A PDF's text through <see cref="IDocumentParser"/>, as an upload's: at most <see cref="PdfSlots"/> at once in this
    /// process, each within <see cref="PdfTimeout"/>; null (listed only) when no slot frees up, it takes too long, or
    /// PdfPig can't read it. Anyone who knows an address can send a PDF, so it never holds the route for long. The
    /// parse gets a token cancelled at <see cref="PdfTimeout"/>, which the parser checks between pages, so it ends
    /// (and frees its slot) once the page it is reading is done, not when the whole PDF is.
    /// </summary>
    private async Task<string?> PdfAsync(ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        if (!await PdfGate.WaitAsync(PdfTimeout, ct))
        {
            logger.LogInformation("An inbound PDF attachment wasn't read: every slot is busy");
            return null;
        }
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PdfTimeout);
        // The slot is released when the parse really ends, even after a timeout.
        var parse = Task.Run(async () =>
        {
            try
            {
                using var stream = new MemoryStream(content.ToArray(), writable: false);
                return (await documents.ParseAsync(stream, "attachment.pdf", "application/pdf", timeout.Token)).Text;
            }
            finally
            {
                PdfGate.Release();
                timeout.Dispose();
            }
        }, CancellationToken.None);
        try
        {
            return InboundText.Clean(await parse.WaitAsync(PdfTimeout, ct));
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogInformation("An inbound PDF attachment wasn't read: it took longer than {Seconds} s", PdfTimeout.TotalSeconds);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogInformation("An inbound PDF attachment wasn't read: {Error}", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>PDFs read at once in this process.</summary>
    public const int PdfSlots = 2;

    /// <summary>Longest a PDF may take to read (and to wait for a slot).</summary>
    public static readonly TimeSpan PdfTimeout = TimeSpan.FromSeconds(15);

    private static readonly SemaphoreSlim PdfGate = new(PdfSlots, PdfSlots);

    /// <summary>
    /// The file name alone (no folders), on one line, at most 200 characters; a long name keeps its extension, which
    /// decides how the attachment is read.
    /// </summary>
    public static string AttachmentName(string? name)
    {
        var value = InboundText.Line(name);
        var slash = value.LastIndexOfAny(['/', '\\']);
        if (slash >= 0)
            value = value[(slash + 1)..];
        value = value.Trim().TrimStart('.');
        if (value.Length == 0)
            return "attachment";
        if (value.Length <= MaxAttachmentNameChars)
            return value;
        var extension = Path.GetExtension(value);
        return extension.Length is > 0 and <= 10
            ? Cut(value[..^extension.Length], MaxAttachmentNameChars - extension.Length, "") + extension
            : Cut(value, MaxAttachmentNameChars, "");
    }

    /// <summary><paramref name="text"/> within <paramref name="max"/> characters, ending in <paramref name="marker"/> when cut.</summary>
    public static string Cut(string text, int max, string marker)
    {
        if (text.Length <= max)
            return text;
        var keep = Math.Max(0, max - marker.Length);
        // Never split a surrogate pair.
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1]))
            keep--;
        return text[..keep] + marker;
    }
}

/// <summary>A message's content as <c>inbound_messages</c> keeps it, before it's given to a source.</summary>
public sealed record InboundMessageContent(
    string MessageIdHash, string? SenderName, string Subject, DateTime? SentAt, string Body,
    IReadOnlyList<InboundAttachment> Attachments, int RawBytes)
{
    public InboundMessage For(Guid sourceId, DateTime receivedAt) =>
        new(sourceId, receivedAt, MessageIdHash, SenderName, Subject, SentAt, Body, Attachments, RawBytes);
}

/// <summary>Text from a message, made safe to store and show.</summary>
public static class InboundText
{
    /// <summary>
    /// Line endings become <c>\n</c>; NUL and the other control characters (but tab and newline) go, and so do
    /// unpaired surrogates, which PostgreSQL can't store.
    /// </summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var normalized = text.ReplaceLineEndings("\n");
        var builder = new StringBuilder(normalized.Length);
        for (var i = 0; i < normalized.Length; i++)
        {
            var c = normalized[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < normalized.Length && char.IsLowSurrogate(normalized[i + 1]))
                {
                    builder.Append(c).Append(normalized[++i]);
                }
                continue;
            }
            if (char.IsLowSurrogate(c) || (char.IsControl(c) && c is not ('\n' or '\t')))
                continue;
            builder.Append(c);
        }
        return builder.ToString().Trim();
    }

    /// <summary><see cref="Clean"/>, then on one line: every run of whitespace (line breaks too) becomes one space.</summary>
    public static string Line(string? text)
    {
        var clean = Clean(text);
        return clean.Length == 0 ? clean : string.Join(' ', clean.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Bytes in <paramref name="charset"/>, else UTF-8 (also when the charset is unknown).</summary>
    public static string Decode(ReadOnlySpan<byte> bytes, string? charset)
    {
        Encoding encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim().Trim('"'));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                // An unknown or unsupported charset (UTF-7 among them): UTF-8.
            }
        }
        try
        {
            return encoding.GetString(bytes);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or NotSupportedException or ArgumentException)
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }
}
