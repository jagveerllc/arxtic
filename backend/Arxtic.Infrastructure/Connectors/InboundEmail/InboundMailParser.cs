using System.Text;
using System.Text.Json;
using Arxtic.Application.Sources.InboundEmail;
using MimeKit;
using MimeKit.Utils;

namespace Arxtic.Infrastructure.Connectors.InboundEmail;

/// <summary>
/// <see cref="IInboundMailParser"/>: raw messages with MimeKit (which comes with MailKit, so no new dependency), and
/// Postmark's JSON and Mailgun's form by their published shapes (fixtures in <c>test/connector-stub/fixtures/mail/</c>).
/// It only reads: nothing a message names is ever fetched. An attachment's bytes are kept only up to the attachment cap
/// (its size is still counted).
/// <para>
/// Every MIME parse (a raw message, a forwarded one, Mailgun's multipart form) is bounded while MimeKit reads, by
/// <see cref="BoundedMime"/>: the depth, the entities, and the bytes read outside a part's content (headers,
/// boundaries, preambles, epilogues), since MimeKit's cost grows with the square of a header's length and every part
/// costs a few kilobytes. Past a bound the parse stops at once with <see cref="InboundMailFormatException"/>, so a small
/// body can't hold the CPU or gigabytes of memory.
/// </para>
/// </summary>
public sealed class InboundMailParser : IInboundMailParser
{
    /// <summary>Deepest MIME nesting parsed.</summary>
    public const int MaxMimeDepth = 32;

    /// <summary>Most MIME parts looked at for attachments, and most of a provider's attachments, headers and form pairs taken.</summary>
    public const int MaxParts = 1000;

    /// <summary>Most MIME entities (parts, multiparts and forwarded messages, at any depth) in one parse; past it, it stops.</summary>
    public const int MaxEntities = 2000;

    /// <summary>
    /// Most bytes MimeKit may read between one entity's content and the next's: a header block (so any one header), a
    /// boundary line, a preamble or an epilogue. Mail servers cap a header near 100 KB (Postfix) or less.
    /// </summary>
    public const int MaxHeaderBytes = 64 * 1024;

    /// <summary>Most such bytes in one parse, all entities together.</summary>
    public const int MaxTotalHeaderBytes = 512 * 1024;

    /// <summary>Largest MIME input parsed: the largest message the route can take (<c>MaxMessageBytes</c>' upper bound).</summary>
    public const int MaxMimeBytes = InboundEmailOptions.MaxMessageBytesLimit;

    /// <summary>Longest address list read: anything longer (no mail server passes one) gives no addresses.</summary>
    public const int MaxAddressChars = MaxHeaderBytes;

    private static readonly ParserOptions Options = new() { MaxMimeDepth = MaxMimeDepth };

    // ---- Raw MIME (the mime and ses formats) ----

    public InboundMail ParseMime(ReadOnlyMemory<byte> message, int maxAttachmentBytes)
    {
        var parsed = BoundedMime.ParseMessage(message);
        if (parsed.Headers.Count == 0)
            throw new InboundMailFormatException("The message has no headers.");

        var from = parsed.From.Mailboxes.FirstOrDefault() ?? parsed.Sender
                   ?? (MailboxAddress.TryParse(parsed.Headers[HeaderId.ReturnPath] ?? string.Empty, out var returnPath) ? returnPath : null);
        var recipients = new List<string>();
        recipients.AddRange(parsed.To.Mailboxes.Select(m => m.Address));
        recipients.AddRange(parsed.Cc.Mailboxes.Select(m => m.Address));
        recipients.AddRange(parsed.Bcc.Mailboxes.Select(m => m.Address));
        foreach (var header in parsed.Headers.Where(h => h.Field.Equals("Delivered-To", StringComparison.OrdinalIgnoreCase)
                                                         || h.Field.Equals("X-Original-To", StringComparison.OrdinalIgnoreCase)))
            recipients.AddRange(Addresses(header.Value));

        return new InboundMail(
            Clean(parsed.MessageId),
            from?.Address,
            from?.Name,
            recipients,
            parsed.Subject ?? string.Empty,
            parsed.Headers.Contains(HeaderId.Date) && parsed.Date != DateTimeOffset.MinValue ? parsed.Date : null,
            Body(() => parsed.TextBody),
            Body(() => parsed.HtmlBody),
            MimeAttachments(parsed, maxAttachmentBytes),
            SpamHeaders(parsed.Headers.Select(h => (h.Field, h.Value))));
    }

    private static string? Body(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static List<InboundMailAttachment> MimeAttachments(MimeMessage message, int maxBytes)
    {
        var attachments = new List<InboundMailAttachment>();
        foreach (var entity in message.BodyParts.Take(MaxParts))
        {
            switch (entity)
            {
                case MessagePart { Message: { } forwarded } part:
                {
                    using var sink = new CappedStream(maxBytes);
                    forwarded.WriteTo(sink);
                    var name = part.ContentDisposition?.FileName ?? $"{(string.IsNullOrWhiteSpace(forwarded.Subject) ? "message" : forwarded.Subject)}.eml";
                    attachments.Add(new InboundMailAttachment(name, "message/rfc822", sink.Length, sink.Content, null));
                    break;
                }
                case MimePart part when part.IsAttachment || (part.FileName is not null && !part.ContentType.IsMimeType("image", "*")):
                {
                    using var sink = new CappedStream(maxBytes);
                    try
                    {
                        part.Content?.DecodeTo(sink);
                    }
                    catch (Exception ex) when (ex is FormatException or InvalidOperationException)
                    {
                        // Undecodable content: listed by name, type and the size read so far.
                        sink.Overflow();
                    }
                    attachments.Add(new InboundMailAttachment(part.FileName ?? "attachment", part.ContentType.MimeType, sink.Length,
                        sink.Content, part.ContentType.Charset));
                    break;
                }
            }
        }
        return attachments;
    }

    // ---- Postmark ----

    public InboundMail ParsePostmark(ReadOnlyMemory<byte> json, int maxAttachmentBytes)
    {
        try
        {
            var reader = new Utf8JsonReader(json.Span, new JsonReaderOptions { MaxDepth = 16 });
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InboundMailFormatException("Postmark's payload isn't a JSON object.");

            var headers = new List<(string, string)>();
            if (root.TryGetProperty("Headers", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var header in list.EnumerateArray().Take(MaxParts))
                    if (Text(header, "Name") is { } name)
                        headers.Add((name, Text(header, "Value") ?? string.Empty));
            string? Header(string name) => headers.FirstOrDefault(h => h.Item1.Equals(name, StringComparison.OrdinalIgnoreCase)).Item2;

            var recipients = new List<string>();
            if (Text(root, "OriginalRecipient") is { } original)
                recipients.Add(original);
            foreach (var field in new[] { "ToFull", "CcFull", "BccFull" })
                if (root.TryGetProperty(field, out var full) && full.ValueKind == JsonValueKind.Array)
                    recipients.AddRange(full.EnumerateArray().Select(r => Text(r, "Email")).OfType<string>());
            foreach (var field in new[] { "To", "Cc", "Bcc" })
                recipients.AddRange(Addresses(Text(root, field)));
            foreach (var (name, value) in headers)
                if (name.Equals("Delivered-To", StringComparison.OrdinalIgnoreCase) || name.Equals("X-Original-To", StringComparison.OrdinalIgnoreCase))
                    recipients.AddRange(Addresses(value));

            var fromFull = root.TryGetProperty("FromFull", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
            var attachments = new List<InboundMailAttachment>();
            if (root.TryGetProperty("Attachments", out var files) && files.ValueKind == JsonValueKind.Array)
                foreach (var file in files.EnumerateArray().Take(MaxParts))
                    attachments.Add(PostmarkAttachment(file, maxAttachmentBytes));

            return new InboundMail(
                Clean(Header("Message-ID")) ?? Clean(Text(root, "MessageID")),
                (fromFull.ValueKind == JsonValueKind.Object ? Text(fromFull, "Email") : null) ?? Addresses(Text(root, "From")).FirstOrDefault(),
                (fromFull.ValueKind == JsonValueKind.Object ? Text(fromFull, "Name") : null) ?? Text(root, "FromName"),
                recipients,
                Text(root, "Subject") ?? string.Empty,
                Date(Text(root, "Date") ?? Header("Date")),
                Text(root, "TextBody"),
                Text(root, "HtmlBody"),
                attachments,
                SpamHeaders(headers));
        }
        catch (JsonException ex)
        {
            throw new InboundMailFormatException("Postmark's payload isn't JSON.", ex);
        }
    }

    private static InboundMailAttachment PostmarkAttachment(JsonElement file, int maxBytes)
    {
        var name = Text(file, "Name") ?? "attachment";
        var type = Text(file, "ContentType") ?? "application/octet-stream";
        var declared = file.TryGetProperty("ContentLength", out var length) && length.TryGetInt64(out var bytes) ? bytes : -1;
        var base64 = Text(file, "Content");
        ReadOnlyMemory<byte>? content = null;
        var size = declared;
        // Base64 is a third longer than its bytes: anything longer than that can't be within the cap.
        if (base64 is not null && base64.Length <= (maxBytes + 2L) / 3 * 4 + 4)
        {
            try
            {
                var decoded = Convert.FromBase64String(base64);
                size = decoded.Length;
                if (decoded.Length <= maxBytes)
                    content = decoded;
            }
            catch (FormatException)
            {
                // Listed only.
            }
        }
        else if (base64 is not null && size < 0)
        {
            size = base64.Length / 4 * 3;
        }
        return new InboundMailAttachment(name, type, Math.Max(0, size), content, ContentTypeCharset(type));
    }

    // ---- Mailgun ----

    /// <summary>The proof's fields, by these names (any case); a value longer than <see cref="MaxProofValueBytes"/> is skipped.</summary>
    private static readonly string[] ProofFields = ["timestamp", "token", "signature"];

    /// <summary>Longest proof value read (a timestamp, a 50-character token, a 64-character signature).</summary>
    public const int MaxProofValueBytes = 1024;

    /// <summary>Most header bytes looked at in one form part while looking for the proof.</summary>
    private const int MaxProofHeaderBytes = 8 * 1024;

    public IReadOnlyDictionary<string, string> ReadMailgunProof(ReadOnlyMemory<byte> body, string? contentType)
    {
        var proof = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (contentType is not null && ContentType.TryParse(contentType, out var type) && type.IsMimeType("multipart", "form-data"))
            ScanMultipartProof(body.Span, type.Boundary, proof);
        else if (contentType is null || contentType.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            ScanUrlEncodedProof(body.Span, proof);
        else
            throw new InboundMailFormatException("Mailgun's post is neither a urlencoded nor a multipart form.");
        return proof;
    }

    /// <summary>
    /// The proof's parts of a multipart form, found by their delimiter lines in the bytes: each part's
    /// <c>Content-Disposition</c> name is read from its first <see cref="MaxProofHeaderBytes"/>, and only a proof field's
    /// value is ever copied. One pass, nothing kept per part.
    /// </summary>
    private static void ScanMultipartProof(ReadOnlySpan<byte> body, string? boundary, Dictionary<string, string> proof)
    {
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 200 || !System.Text.Ascii.IsValid(boundary))
            throw new InboundMailFormatException("Mailgun's form has no usable boundary.");
        var delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        var at = NextDelimiter(body, 0, delimiter);
        while (at >= 0 && proof.Count < ProofFields.Length)
        {
            var afterDelimiter = at + delimiter.Length;
            if (body[afterDelimiter..].StartsWith("--"u8))
                return;
            var lineEnd = body[afterDelimiter..].IndexOf((byte)'\n');
            if (lineEnd < 0)
                return;
            var start = afterDelimiter + lineEnd + 1;
            var next = NextDelimiter(body, start, delimiter);
            ReadProofPart(body[start..(next < 0 ? body.Length : next)], proof);
            at = next;
        }
    }

    /// <summary>The next delimiter line at or after <paramref name="from"/> (it must begin a line), or -1.</summary>
    private static int NextDelimiter(ReadOnlySpan<byte> body, int from, ReadOnlySpan<byte> delimiter)
    {
        while (from < body.Length)
        {
            var found = body[from..].IndexOf(delimiter);
            if (found < 0)
                return -1;
            var at = from + found;
            if (at == 0 || body[at - 1] == (byte)'\n')
                return at;
            from = at + 1;
        }
        return -1;
    }

    /// <summary>One form part: kept when its name is a proof field's (not a file), seen for the first time, and short.</summary>
    private static void ReadProofPart(ReadOnlySpan<byte> part, Dictionary<string, string> proof)
    {
        // The line break before the next delimiter belongs to the delimiter.
        if (part.EndsWith("\r\n"u8))
            part = part[..^2];
        else if (part.EndsWith("\n"u8))
            part = part[..^1];

        string? field = null;
        var position = 0;
        while (true)
        {
            if (position > MaxProofHeaderBytes)
                return;
            var lineEnd = part[position..].IndexOf((byte)'\n');
            if (lineEnd < 0)
                return;
            var line = part.Slice(position, lineEnd);
            position += lineEnd + 1;
            if (line.EndsWith("\r"u8))
                line = line[..^1];
            if (line.IsEmpty)
                break;
            const string disposition = "content-disposition:";
            if (line.Length > disposition.Length && System.Text.Ascii.EqualsIgnoreCase(line[..disposition.Length], disposition))
                field = DispositionField(line[disposition.Length..]);
        }
        var value = part[position..];
        if (field is not null && !proof.ContainsKey(field) && value.Length <= MaxProofValueBytes)
            proof[field] = Encoding.UTF8.GetString(value);
    }

    /// <summary>The proof field a <c>Content-Disposition</c> value names, or null (another name, or a file).</summary>
    private static string? DispositionField(ReadOnlySpan<byte> value)
    {
        string? field = null;
        foreach (var range in value.Split((byte)';'))
        {
            var parameter = value[range].Trim(" \t"u8);
            var equals = parameter.IndexOf((byte)'=');
            if (equals < 0)
                continue;
            var name = parameter[..equals].TrimEnd(" \t"u8);
            var given = parameter[(equals + 1)..].Trim(" \t"u8);
            if (given.Length >= 2 && given[0] == (byte)'"' && given[^1] == (byte)'"')
                given = given[1..^1];
            if (System.Text.Ascii.EqualsIgnoreCase(name, "filename"u8))
                return null;
            if (System.Text.Ascii.EqualsIgnoreCase(name, "name"u8))
                field = ProofField(given);
        }
        return field;
    }

    private static string? ProofField(ReadOnlySpan<byte> name)
    {
        foreach (var field in ProofFields)
            if (System.Text.Ascii.EqualsIgnoreCase(name, field))
                return field;
        return null;
    }

    /// <summary>The proof's pairs of a urlencoded form, found by their names in the bytes: only their values are decoded.</summary>
    private static void ScanUrlEncodedProof(ReadOnlySpan<byte> body, Dictionary<string, string> proof)
    {
        while (!body.IsEmpty && proof.Count < ProofFields.Length)
        {
            var ampersand = body.IndexOf((byte)'&');
            var pair = ampersand < 0 ? body : body[..ampersand];
            body = ampersand < 0 ? [] : body[(ampersand + 1)..];
            var equals = pair.IndexOf((byte)'=');
            if (equals <= 0 || ProofField(pair[..equals]) is not { } field || proof.ContainsKey(field)
                || pair.Length - equals - 1 > 3 * MaxProofValueBytes)
                continue;
            var value = Unescape(Encoding.UTF8.GetString(pair[(equals + 1)..]));
            if (value.Length <= MaxProofValueBytes)
                proof[field] = value;
        }
    }

    public MailgunPost ParseMailgun(ReadOnlyMemory<byte> body, string? contentType, int maxAttachmentBytes)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<InboundMailAttachment>();
        if (contentType is not null && ContentType.TryParse(contentType, out var type) && type.IsMimeType("multipart", "form-data"))
            ReadMultipart(contentType, body, fields, files, maxAttachmentBytes);
        else if (contentType is null || contentType.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            ReadUrlEncoded(body.Span, fields);
        else
            throw new InboundMailFormatException("Mailgun's post is neither a urlencoded nor a multipart form.");

        var headers = new List<(string, string)>();
        if (fields.TryGetValue("message-headers", out var headerJson))
        {
            try
            {
                using var document = JsonDocument.Parse(headerJson, new JsonDocumentOptions { MaxDepth = 8 });
                if (document.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var pair in document.RootElement.EnumerateArray().Take(MaxParts))
                        if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2
                            && pair[0].ValueKind == JsonValueKind.String && pair[1].ValueKind == JsonValueKind.String)
                            headers.Add((pair[0].GetString()!, pair[1].GetString()!));
            }
            catch (JsonException)
            {
                // No headers: the fields alone.
            }
        }
        string? Header(string name) => headers.FirstOrDefault(h => h.Item1.Equals(name, StringComparison.OrdinalIgnoreCase)).Item2
                                       ?? fields.GetValueOrDefault(name);

        var recipients = new List<string>();
        recipients.AddRange(Addresses(fields.GetValueOrDefault("recipient")));
        foreach (var (name, value) in headers)
            if (name.Equals("To", StringComparison.OrdinalIgnoreCase) || name.Equals("Cc", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Delivered-To", StringComparison.OrdinalIgnoreCase) || name.Equals("X-Original-To", StringComparison.OrdinalIgnoreCase))
                recipients.AddRange(Addresses(value));

        var from = Mailbox(fields.GetValueOrDefault("from") ?? Header("From"));
        var mail = new InboundMail(
            Clean(Header("Message-Id")),
            from?.Address ?? Addresses(fields.GetValueOrDefault("sender")).FirstOrDefault(),
            from?.Name,
            recipients,
            fields.GetValueOrDefault("subject") ?? Header("Subject") ?? string.Empty,
            Date(Header("Date")),
            fields.GetValueOrDefault("body-plain"),
            fields.GetValueOrDefault("body-html"),
            files,
            headers.Any(h => h.Item1.Equals("X-Mailgun-Sflag", StringComparison.OrdinalIgnoreCase) && IsYes(h.Item2))
            || IsYes(fields.GetValueOrDefault("X-Mailgun-Sflag")));
        return new MailgunPost(fields, mail);
    }

    private static void ReadMultipart(string contentType, ReadOnlyMemory<byte> body, Dictionary<string, string> fields,
        List<InboundMailAttachment> files, int maxBytes)
    {
        if (BoundedMime.ParseEntity(contentType, body) is not Multipart form)
            throw new InboundMailFormatException("Mailgun's form isn't multipart.");

        foreach (var part in form.OfType<MimePart>().Take(MaxParts))
        {
            var name = part.ContentDisposition?.Parameters["name"];
            if (string.IsNullOrEmpty(name))
                continue;
            using var sink = new CappedStream(part.FileName is null ? int.MaxValue : maxBytes);
            try
            {
                part.Content?.DecodeTo(sink);
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException)
            {
                sink.Overflow();
            }
            if (part.FileName is null)
            {
                if (sink.Content is { } value && !fields.ContainsKey(name))
                    fields[name] = Encoding.UTF8.GetString(value.Span);
            }
            else if (name.StartsWith("attachment-", StringComparison.OrdinalIgnoreCase))
            {
                files.Add(new InboundMailAttachment(part.FileName, part.ContentType.MimeType, sink.Length, sink.Content, part.ContentType.Charset));
            }
        }
    }

    /// <summary>The first <see cref="MaxParts"/> pairs, split on the bytes (an ampersand is never inside a UTF-8 sequence).</summary>
    private static void ReadUrlEncoded(ReadOnlySpan<byte> body, Dictionary<string, string> fields)
    {
        var pairs = 0;
        while (!body.IsEmpty && pairs < MaxParts)
        {
            var ampersand = body.IndexOf((byte)'&');
            var pair = ampersand < 0 ? body : body[..ampersand];
            body = ampersand < 0 ? [] : body[(ampersand + 1)..];
            if (pair.IsEmpty)
                continue;
            pairs++;
            var equals = pair.IndexOf((byte)'=');
            var name = Unescape(Encoding.UTF8.GetString(equals < 0 ? pair : pair[..equals]));
            if (name.Length > 0 && !fields.ContainsKey(name))
                fields[name] = equals < 0 ? string.Empty : Unescape(Encoding.UTF8.GetString(pair[(equals + 1)..]));
        }
    }

    private static string Unescape(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    // ---- Shared ----

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>The addresses in a header value (display names, groups and comments allowed); none when it doesn't parse.</summary>
    private static IEnumerable<string> Addresses(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxAddressChars && InternetAddressList.TryParse(Options, value, out var list)
            ? list.Mailboxes.Select(m => m.Address).ToList()
            : [];

    private static MailboxAddress? Mailbox(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxAddressChars && InternetAddressList.TryParse(Options, value, out var list)
            ? list.Mailboxes.FirstOrDefault()
            : null;

    private static DateTimeOffset? Date(string? value) =>
        !string.IsNullOrWhiteSpace(value) && DateUtils.TryParse(value, out var date) ? date : null;

    /// <summary>A Message-ID without its angle brackets, or null when there's none.</summary>
    private static string? Clean(string? messageId)
    {
        var value = messageId?.Trim().Trim('<', '>').Trim();
        return string.IsNullOrEmpty(value) ? null : value.Length > 998 ? value[..998] : value;
    }

    private static string? ContentTypeCharset(string type) =>
        type.Length <= 1024 && ContentType.TryParse(type, out var parsed) ? parsed.Charset : null;

    /// <summary>SpamAssassin's verdict (Postmark passes it on; an MTA may add it): <c>X-Spam-Status: Yes</c> or <c>X-Spam-Flag: YES</c>.</summary>
    private static bool SpamHeaders(IEnumerable<(string Name, string Value)> headers) =>
        headers.Any(h => (h.Name.Equals("X-Spam-Status", StringComparison.OrdinalIgnoreCase) || h.Name.Equals("X-Spam-Flag", StringComparison.OrdinalIgnoreCase))
                         && IsYes(h.Value));

    private static bool IsYes(string? value) =>
        value is not null && value.TrimStart().StartsWith("yes", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// MimeKit's parser, bounded while it reads (<see cref="InboundMailParser"/>'s limits). Its events say where each entity
/// begins and ends: between a leaf part's begin and end it reads content, which may be long; anywhere else it reads
/// headers, boundaries, preambles and epilogues, which the input stream caps per stretch and in total. A cap reached
/// throws <see cref="InboundMailFormatException"/> from inside the parse, so it stops there.
/// </summary>
internal static class BoundedMime
{
    private static readonly ParserOptions Options = new() { MaxMimeDepth = InboundMailParser.MaxMimeDepth };

    public static MimeMessage ParseMessage(ReadOnlyMemory<byte> message) =>
        Parse(message, parser => parser.ParseMessage(), "The message isn't MIME.");

    /// <summary>An entity of <paramref name="contentType"/> whose content is <paramref name="body"/> (a posted form).</summary>
    public static MimeEntity ParseEntity(string contentType, ReadOnlyMemory<byte> body)
    {
        if (contentType.Length > 1024 || contentType.AsSpan().IndexOfAny('\r', '\n') >= 0)
            throw new InboundMailFormatException("The form's content type is too long.");
        var header = Encoding.UTF8.GetBytes($"Content-Type: {contentType}\r\n\r\n");
        var whole = new byte[header.Length + body.Length];
        header.CopyTo(whole, 0);
        body.CopyTo(whole.AsMemory(header.Length));
        return Parse(whole, parser => parser.ParseEntity(), "The form isn't multipart.");
    }

    private static T Parse<T>(ReadOnlyMemory<byte> input, Func<MimeParser, T> parse, string notMime)
    {
        if (input.Length > InboundMailParser.MaxMimeBytes)
            throw new InboundMailFormatException("The message is too large to read.");
        try
        {
            using var stream = new BoundedStream(input);
            var parser = new MimeParser(Options, stream, persistent: false);
            var entities = 0;
            parser.MimeEntityBegin += (_, e) =>
            {
                if (++entities > InboundMailParser.MaxEntities)
                    throw new InboundMailFormatException($"The message has more than {InboundMailParser.MaxEntities} parts.");
                if (e.Entity is Multipart or MessagePart)
                    stream.Headers();
                else
                    stream.Content();
            };
            parser.MimeEntityEnd += (_, _) => stream.Headers();
            return parse(parser);
        }
        catch (Exception ex) when (ex is FormatException or ParseException or InvalidOperationException or ArgumentException)
        {
            throw new InboundMailFormatException(notMime, ex);
        }
    }

    /// <summary>The input, read only; outside content, a read past the header caps throws.</summary>
    private sealed class BoundedStream(ReadOnlyMemory<byte> input) : Stream
    {
        private int _position;
        private bool _inContent;
        private int _stretchStart;
        private long _headerBytes;

        /// <summary>The parser now reads headers, a boundary, a preamble or an epilogue.</summary>
        public void Headers()
        {
            if (!_inContent)
                _headerBytes += _position - _stretchStart;
            _inContent = false;
            _stretchStart = _position;
        }

        /// <summary>The parser now reads a leaf part's content.</summary>
        public void Content()
        {
            if (!_inContent)
                _headerBytes += _position - _stretchStart;
            _inContent = true;
        }

        public override int Read(Span<byte> buffer)
        {
            if (!_inContent)
            {
                var stretch = _position - _stretchStart;
                if (stretch > InboundMailParser.MaxHeaderBytes)
                    throw new InboundMailFormatException($"A header block is longer than {InboundMailParser.MaxHeaderBytes / 1024} KiB.");
                if (_headerBytes + stretch > InboundMailParser.MaxTotalHeaderBytes)
                    throw new InboundMailFormatException($"The headers are longer than {InboundMailParser.MaxTotalHeaderBytes / 1024} KiB in all.");
            }
            var count = Math.Min(buffer.Length, input.Length - _position);
            input.Span.Slice(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => input.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>A write-only stream that keeps at most so many bytes and counts the rest.</summary>
internal sealed class CappedStream(int maxBytes) : Stream
{
    private MemoryStream? _buffer = new();

    /// <summary>The bytes, or null when more than the cap were written.</summary>
    public ReadOnlyMemory<byte>? Content =>
        // Typed, so a dropped buffer is null rather than an empty memory (an array's conversion turns null into empty).
        _buffer is null ? (ReadOnlyMemory<byte>?)null : new ReadOnlyMemory<byte>(_buffer.ToArray());

    public void Overflow() => _buffer = null;

    public override long Length => _length;
    private long _length;

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _length += buffer.Length;
        if (_buffer is null)
            return;
        if (_length > maxBytes)
        {
            _buffer = null;
            return;
        }
        _buffer.Write(buffer);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Position { get => _length; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
