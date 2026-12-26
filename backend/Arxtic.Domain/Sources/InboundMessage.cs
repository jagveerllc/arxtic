using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Sources;

/// <summary>
/// A message an InboundEmail source received (CONTRACTS C40.4), stored sanitized: Markdown text, the sender's display
/// name only, and attachments as extracted text. The source reads them as items, keyed by <see cref="MessageIdHash"/>.
/// </summary>
public class InboundMessage
{
    public const int MaxSenderNameChars = 200;
    public const int MaxSubjectChars = 500;
    public const int MaxBodyChars = 100 * 1024;
    public const int MaxAttachmentTextChars = 50 * 1024;

    public Guid Id { get; private set; }
    public Guid SourceId { get; private set; }
    public DateTime ReceivedAt { get; private set; }

    /// <summary>SHA-256 hex of the Message-ID, or of the body when there is none; one per source.</summary>
    public string MessageIdHash { get; private set; } = string.Empty;

    public string? SenderName { get; private set; }
    public string Subject { get; private set; } = string.Empty;
    public DateTime? SentAt { get; private set; }
    public string BodyMarkdown { get; private set; } = string.Empty;
    public IReadOnlyList<InboundAttachment> Attachments { get; private set; } = [];

    /// <summary>The size of the message as it arrived, in bytes.</summary>
    public int RawBytes { get; private set; }

    private InboundMessage() { } // For EF Core

    public InboundMessage(
        Guid sourceId, DateTime receivedAt, string messageIdHash, string? senderName, string subject, DateTime? sentAt,
        string bodyMarkdown, IEnumerable<InboundAttachment> attachments, int rawBytes)
    {
        if (sourceId == Guid.Empty)
            throw new ArgumentException("Source id is required", nameof(sourceId));
        if (messageIdHash is not { Length: 64 } || !messageIdHash.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("The Message-ID hash is 64 lower-case hex characters", nameof(messageIdHash));
        if (rawBytes < 0)
            throw new RuleException(400, "The size can't be negative");

        Id = Guid.NewGuid();
        SourceId = sourceId;
        ReceivedAt = receivedAt;
        MessageIdHash = messageIdHash;
        SenderName = string.IsNullOrWhiteSpace(senderName) ? null : Cut(senderName.Trim(), MaxSenderNameChars);
        Subject = Cut(subject?.Trim() ?? string.Empty, MaxSubjectChars);
        SentAt = sentAt;
        BodyMarkdown = Cut(bodyMarkdown ?? string.Empty, MaxBodyChars);
        Attachments = attachments.Select(a => a with { Text = a.Text is null ? null : Cut(a.Text, MaxAttachmentTextChars) }).ToList();
        RawBytes = rawBytes;
    }

    private static string Cut(string value, int max) => value.Length > max ? value[..max] : value;
}

/// <summary>An attachment of an <see cref="InboundMessage"/>: its name, type and size, and its text when it was read.</summary>
public sealed record InboundAttachment(string Name, string Type, long Size, string? Text);

/// <summary>
/// An InboundEmail source's address token (CONTRACTS C40.4): looked up by its SHA-256, and kept encrypted
/// (C33.2) so Edit-level members can see the address again.
/// </summary>
public class InboundAddress
{
    public Guid SourceId { get; private set; }

    /// <summary>SHA-256 hex of the token.</summary>
    public string TokenHash { get; private set; } = string.Empty;

    public string TokenCiphertext { get; private set; } = string.Empty;
    public DateTime CreatedAt { get; private set; }

    /// <summary>When the token was last replaced; its creation until then.</summary>
    public DateTime RotatedAt { get; private set; }

    private InboundAddress() { } // For EF Core

    public InboundAddress(Guid sourceId, string tokenHash, string tokenCiphertext, DateTime now)
    {
        if (sourceId == Guid.Empty)
            throw new ArgumentException("Source id is required", nameof(sourceId));

        SourceId = sourceId;
        Set(tokenHash, tokenCiphertext);
        CreatedAt = now;
        RotatedAt = now;
    }

    /// <summary>A new token; the old address stops at once.</summary>
    public void Rotate(string tokenHash, string tokenCiphertext, DateTime now)
    {
        Set(tokenHash, tokenCiphertext);
        RotatedAt = now;
    }

    private void Set(string tokenHash, string tokenCiphertext)
    {
        if (tokenHash is not { Length: 64 } || !tokenHash.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("The token hash is 64 lower-case hex characters", nameof(tokenHash));
        if (string.IsNullOrEmpty(tokenCiphertext))
            throw new ArgumentException("The encrypted token is required", nameof(tokenCiphertext));

        TokenHash = tokenHash;
        TokenCiphertext = tokenCiphertext;
    }
}
