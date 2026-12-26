using System.Globalization;
using System.Text;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.InboundEmail;

/// <summary>
/// The InboundEmail connector (CONTRACTS C40.5): reads the messages <c>POST /api/hooks/email</c> stored for the source,
/// never the network. A fetch reads the last <c>windowDays</c>, the newest <c>maxMessages</c>, newest first, so the
/// check's text cap trims the oldest mail. Its validator is <c>email:&lt;the newest message's id&gt;</c>, and each
/// message is an item keyed <c>email:&lt;message_id_hash&gt;</c>, so Add new items works unchanged.
/// </summary>
public sealed class InboundEmailConnector(IInboundEmailStore store, IOptions<InboundEmailOptions> options, TimeProvider time) : ISourceConnector
{
    public const string ValidatorPrefix = "email:";

    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        var settings = InboundEmailSettings.TryParse(source.ConnectionConfig, out var problem)
                       ?? throw new SourceReadException(problem!);
        var since = time.GetUtcNow().UtcDateTime.AddDays(-settings.WindowDays);
        var messages = await store.ListRecentAsync(source.Id, since, settings.MaxMessages, cancellationToken);
        var etag = ValidatorPrefix + (messages.Count == 0 ? "none" : messages[0].Id.ToString("D"));
        if (previous?.ETag == etag)
            return ConnectorFetch.Unmodified(etag);

        var items = messages.Select(m => new SourceItem(
            ItemKey(m), Title(m), null, new DateTimeOffset(Utc(m.SentAt ?? m.ReceivedAt)), Cut(m.BodyMarkdown, SourceSnapshot.MaxItemTextChars))).ToList();
        return ConnectorFetch.Content(Text(messages, settings), "text/markdown", etag, items: items);
    }

    public string? ValidateConfig(string? connectionConfig)
    {
        InboundEmailSettings.TryParse(connectionConfig, out var problem);
        return problem;
    }

    /// <summary>
    /// The address is its hook, so no hook modes; it lists items. Available only while inbound email is on: a format,
    /// a template and the format's secret are set.
    /// </summary>
    public ConnectorDescriptor Describe() => new(
        ConnectorType.InboundEmail, "Email", ConnectorGroup.Email, CredentialProvider: null, CredentialNeed.None, [],
        [
            new ConfigField("allowedSenders", "Allowed senders", ConfigFieldKind.StringList, Required: false,
                Help: "Addresses (alice@example.org) or whole domains (@example.org) whose mail is kept, one per line. " +
                      "Left empty, anyone who knows the source's address can send to it.",
                Placeholder: "@example.org", MaxLength: InboundEmailSettings.MaxSenderLength, Max: InboundEmailSettings.MaxAllowedSenders),
            new ConfigField("windowDays", "Days of mail to read", ConfigFieldKind.Number, Required: false,
                Help: $"Messages from the last so many days. {InboundEmailSettings.DefaultWindowDays} when left empty.",
                Placeholder: InboundEmailSettings.DefaultWindowDays.ToString(CultureInfo.InvariantCulture),
                Min: 1, Max: InboundEmailSettings.MaxWindowDays),
            new ConfigField("maxMessages", "Most messages to read", ConfigFieldKind.Number, Required: false,
                Help: $"The newest so many messages. {InboundEmailSettings.DefaultMaxMessages} when left empty.",
                Placeholder: InboundEmailSettings.DefaultMaxMessages.ToString(CultureInfo.InvariantCulture),
                Min: 1, Max: InboundEmailSettings.MaxMaxMessages),
            new ConfigField("attachments", "Read attachments", ConfigFieldKind.Boolean, Required: false,
                Help: "Text, Markdown, CSV and PDF attachments are read; others are listed by name. Images and remote content are never loaded.")
        ],
        HookModes: [], AppHook: false, ListsItems: true, CheckInterval.Daily, Available: options.Value.Enabled);

    public static string ItemKey(InboundMessage message) => $"email:{message.MessageIdHash}";

    private static string Title(InboundMessage message) => message.Subject.Length > 0 ? message.Subject : "(no subject)";

    /// <summary>
    /// Per message: <c>## &lt;subject&gt;</c>, then <c>&lt;sender name&gt; · &lt;UTC time&gt;</c>, the body, and each
    /// attachment as <c>Attachment &lt;name&gt;:</c> followed by its text (or what it is, when it wasn't read).
    /// </summary>
    internal static string Text(IReadOnlyList<InboundMessage> messages, InboundEmailSettings settings)
    {
        if (messages.Count == 0)
            return $"No email has arrived in the last {settings.WindowDays} days.";
        var builder = new StringBuilder();
        foreach (var message in messages)
        {
            if (builder.Length > 0)
                builder.Append("\n\n");
            builder.Append("## ").Append(Title(message)).Append("\n\n");
            var at = Utc(message.SentAt ?? message.ReceivedAt).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
            builder.Append(message.SenderName is { } name ? $"{name} · {at}" : at).Append("\n\n");
            if (message.BodyMarkdown.Length > 0)
                builder.Append(message.BodyMarkdown).Append('\n');
            foreach (var attachment in message.Attachments)
            {
                builder.Append("\nAttachment ").Append(attachment.Name).Append(':');
                builder.Append(attachment.Text is { Length: > 0 } text
                    ? "\n" + text + "\n"
                    : $" ({attachment.Type}, {Size(attachment.Size)}, not read)\n");
            }
        }
        return builder.ToString();
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MB"
    };

    private static string Cut(string text, int max) => InboundMessageBuilder.Cut(text, max, "");

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
