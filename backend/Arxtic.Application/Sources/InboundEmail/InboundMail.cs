using Arxtic.Domain.Sources;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>
/// A message as a provider delivered it, parsed but not yet sanitized (CONTRACTS C40.3 step 1): from raw MIME (the
/// <c>mime</c> and <c>ses</c> formats) or from the provider's fields (<c>postmark</c>, <c>mailgun</c>). Everything in
/// it is the sender's, so untrusted.
/// </summary>
/// <param name="MessageId">The <c>Message-ID</c> without angle brackets, or null when there's none.</param>
/// <param name="FromAddress">The <c>From</c> address (else the envelope sender), for <c>allowedSenders</c> only.</param>
/// <param name="FromName">The <c>From</c> display name, decoded.</param>
/// <param name="Recipients">Every address it was sent to: To, Cc, Delivered-To, X-Original-To and the provider's own recipient fields.</param>
/// <param name="SentAt">Its <c>Date</c>, when it has a valid one.</param>
/// <param name="Text">The <c>text/plain</c> body, when there is one.</param>
/// <param name="Html">The <c>text/html</c> body, when there is one.</param>
/// <param name="Spam">The provider marked it as spam or as carrying a virus.</param>
public sealed record InboundMail(
    string? MessageId,
    string? FromAddress,
    string? FromName,
    IReadOnlyList<string> Recipients,
    string Subject,
    DateTimeOffset? SentAt,
    string? Text,
    string? Html,
    IReadOnlyList<InboundMailAttachment> Attachments,
    bool Spam);

/// <summary>
/// An attachment as delivered. <paramref name="Content"/> holds its decoded bytes when it's no larger than
/// <c>Sources:InboundEmail:MaxAttachmentBytes</c>, else null (it's then listed by name, type and size only).
/// </summary>
/// <param name="Size">Its decoded size in bytes (as the provider gave it, when it didn't send the bytes).</param>
/// <param name="Charset">The part's declared charset, for text attachments.</param>
public sealed record InboundMailAttachment(string Name, string ContentType, long Size, ReadOnlyMemory<byte>? Content, string? Charset);

/// <summary>
/// Reads what a provider posts into an <see cref="InboundMail"/> (CONTRACTS C40.2, C40.3 step 1). Never fetches
/// anything. Every MIME parse is bounded while it reads (depth, parts, header bytes); past a bound, and whenever the
/// input can't be read, it throws <see cref="InboundMailFormatException"/>.
/// </summary>
public interface IInboundMailParser
{
    /// <summary>A raw RFC 822 message.</summary>
    InboundMail ParseMime(ReadOnlyMemory<byte> message, int maxAttachmentBytes);

    /// <summary>Postmark's inbound webhook JSON.</summary>
    InboundMail ParsePostmark(ReadOnlyMemory<byte> json, int maxAttachmentBytes);

    /// <summary>
    /// Only Mailgun's proof (<c>timestamp</c>, <c>token</c>, <c>signature</c>, the first of each), read straight from the
    /// bytes of the form, before anything else in it is parsed: a post isn't parsed until its proof holds.
    /// </summary>
    IReadOnlyDictionary<string, string> ReadMailgunProof(ReadOnlyMemory<byte> body, string? contentType);

    /// <summary>
    /// The form a Mailgun route's <c>forward()</c> posts (urlencoded, or multipart with attachments): its text fields
    /// and the message.
    /// </summary>
    MailgunPost ParseMailgun(ReadOnlyMemory<byte> body, string? contentType, int maxAttachmentBytes);
}

/// <summary>A Mailgun post: its text fields by name (first value wins) and the message they describe.</summary>
public sealed record MailgunPost(IReadOnlyDictionary<string, string> Fields, InboundMail Mail);

/// <summary>A delivery that isn't the format it should be. It's accepted and dropped, so the provider doesn't retry it.</summary>
public sealed class InboundMailFormatException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// An email's HTML as Markdown with nothing active or remote left (CONTRACTS C40.3 step 4): scripts, styles, comments,
/// forms, event handlers, images and frames removed; links kept only for http, https and mailto. Never fetches.
/// </summary>
public interface IInboundHtml
{
    /// <summary>
    /// The Markdown; throws <see cref="SourceReadException"/> when the HTML is
    /// past the extractor's limits, and <see cref="Connectors.SourceBusyException"/> when no conversion slot is free.
    /// </summary>
    Task<string> ToMarkdownAsync(string html, CancellationToken ct);
}

/// <summary><c>inbound_messages</c> and <c>inbound_addresses</c> (CONTRACTS C40.4).</summary>
public interface IInboundEmailStore
{
    /// <summary>The source's address, tracked.</summary>
    Task<InboundAddress?> GetAddressAsync(Guid sourceId, CancellationToken ct);

    /// <summary>The addresses of these sources, read only.</summary>
    Task<IReadOnlyDictionary<Guid, InboundAddress>> ListAddressesAsync(IReadOnlyCollection<Guid> sourceIds, CancellationToken ct);

    /// <summary>The addresses whose token hash is one of <paramref name="tokenHashes"/>, read only.</summary>
    Task<IReadOnlyList<InboundAddress>> FindAddressesAsync(IReadOnlyCollection<string> tokenHashes, CancellationToken ct);

    Task AddAddressAsync(InboundAddress address, CancellationToken ct);

    Task<bool> HasMessageAsync(Guid sourceId, string messageIdHash, CancellationToken ct);

    /// <summary>Whether <c>hook_deliveries</c> holds this delivery (recorded with <c>ISourceHookStore.TryRecordDeliveryAsync</c>).</summary>
    Task<bool> HasDeliveryAsync(string provider, string deliveryKey, CancellationToken ct);

    /// <summary>Removes a delivery recorded for a request that then failed on this side, so its retry is taken.</summary>
    Task ForgetDeliveryAsync(string provider, string deliveryKey, CancellationToken ct);

    /// <summary>How many messages the source has received since <paramref name="sinceUtc"/>.</summary>
    Task<int> CountReceivedSinceAsync(Guid sourceId, DateTime sinceUtc, CancellationToken ct);

    /// <summary>Stores the message on its own; false when the source already has one with its Message-ID hash.</summary>
    Task<bool> TryAddMessageAsync(InboundMessage message, CancellationToken ct);

    /// <summary>The source's messages received since <paramref name="sinceUtc"/>, newest first, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<InboundMessage>> ListRecentAsync(Guid sourceId, DateTime sinceUtc, int max, CancellationToken ct);

    /// <summary>Deletes messages received before <paramref name="beforeUtc"/>, and each source's past its newest <paramref name="keepPerSource"/>.</summary>
    Task<int> PruneAsync(DateTime beforeUtc, int keepPerSource, CancellationToken ct);

    Task SaveChangesAsync(CancellationToken ct);
}
