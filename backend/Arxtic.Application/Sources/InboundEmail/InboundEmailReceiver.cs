using System.Diagnostics;
using Arxtic.Application.Connectors;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>A delivery to <c>POST /api/hooks/email</c>: the request's headers (case-insensitive) and its whole body.</summary>
public sealed record InboundEmailRequest(IReadOnlyDictionary<string, string> Headers, ReadOnlyMemory<byte> Body, DateTimeOffset ReceivedAt);

/// <summary>
/// <c>POST /api/hooks/email</c> (CONTRACTS C40.2, C40.3), for the one format this server is set to.
/// <list type="number">
/// <item><b>Proof.</b> Postmark's Basic auth, Mailgun's signature (with a fresh timestamp, and its token used once), an
/// SNS signature by a certificate from <c>sns.&lt;region&gt;.amazonaws.com</c> for the configured topic, or the
/// <c>mime</c> format's bearer secret. Anything else is a 404, as is every request while inbound email is off.</item>
/// <item><b>Delivery.</b> The recipients are matched against the address template; for each InboundEmail source a
/// token names, the message is dropped (spam, a sender outside <c>allowedSenders</c>, a Message-ID it has, past the
/// day's cap) or stored, and a check is requested.</item>
/// </list>
/// Once the proof holds, the answer is accepted (200, empty) whatever became of the message, so neither a sender nor
/// the provider learns whether an address exists, and a message nobody can read isn't retried for hours. Only the
/// server's own faults answer otherwise: 429 when no HTML conversion slot is free, 500 on a failure. Logs hold the
/// format, the outcome and the time taken; never an address, a subject, a token or a secret. It never calls the model.
/// </summary>
public sealed class InboundEmailReceiver(
    IOptions<InboundEmailOptions> options,
    IInboundMailParser parser,
    InboundMessageBuilder builder,
    IInboundEmailStore store,
    ISourceHookStore deliveries,
    ISourceRepository sources,
    IProjectRepository projects,
    IWorkspaceRepository workspaces,
    TimeProvider clock,
    ISnsClient sns,
    ISourceCheckRequests checks,
    ILogger<InboundEmailReceiver> logger)
{
    /// <summary>Most recipients examined per message.</summary>
    public const int MaxRecipients = 50;

    /// <summary>When to try again after a busy answer.</summary>
    public static readonly TimeSpan BusyRetryAfter = TimeSpan.FromMinutes(1);

    /// <summary><c>hook_deliveries.provider</c> for Mailgun tokens and SNS message IDs.</summary>
    public const string MailgunDeliveries = "mailgun";
    public const string SesDeliveries = "ses";

    public async Task<HookAnswer> ReceiveAsync(InboundEmailRequest request, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        string outcome;
        HookAnswer answer;
        try
        {
            (answer, outcome) = await HandleAsync(request, ct);
        }
        catch (SourceBusyException)
        {
            (answer, outcome) = (HookAnswer.TooMany(BusyRetryAfter), "busy");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError("Inbound email failed: {Error}", ex.GetType().Name);
            (answer, outcome) = (HookAnswer.Failed, "failed");
        }
        logger.LogInformation("Inbound email ({Format}): {Outcome} in {Milliseconds} ms",
            options.Value.ParsedFormat?.ToString().ToLowerInvariant() ?? "off", outcome,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return answer;
    }

    private async Task<(HookAnswer, string)> HandleAsync(InboundEmailRequest request, CancellationToken ct)
    {
        var settings = options.Value;
        var max = settings.MaxAttachmentBytes;
        switch (settings.ParsedFormat)
        {
            case InboundEmailFormat.Postmark:
                if (!InboundEmailAuth.Basic(request.Headers, settings.Secret))
                    return Refused();
                return await DeliverAsync(() => parser.ParsePostmark(request.Body, max), request, ct);

            case InboundEmailFormat.Mime:
                if (!InboundEmailAuth.Bearer(request.Headers, settings.Secret))
                    return Refused();
                return await DeliverAsync(() => parser.ParseMime(request.Body, max), request, ct);

            case InboundEmailFormat.Mailgun:
            {
                // The signature is in the form, so only its three fields are read first, straight from the bytes; the
                // form itself is parsed once the proof holds. The signature covers only the timestamp and token, and a
                // token is used once: a captured one can't carry another body.
                var contentType = request.Headers.GetValueOrDefault("Content-Type");
                IReadOnlyDictionary<string, string> proof;
                try
                {
                    proof = parser.ReadMailgunProof(request.Body, contentType);
                }
                catch (InboundMailFormatException)
                {
                    return Refused();
                }
                if (InboundEmailAuth.Mailgun(proof, settings.MailgunSigningKey, request.ReceivedAt) is not { } token)
                    return Refused();
                if (!await deliveries.TryRecordDeliveryAsync(MailgunDeliveries, token, request.ReceivedAt.UtcDateTime, ct))
                    return (HookAnswer.Accepted, "replayed");
                try
                {
                    return await DeliverAsync(() => parser.ParseMailgun(request.Body, contentType, max).Mail, request, ct);
                }
                catch
                {
                    // Our own failure (busy, the database): forget the token, so Mailgun's retry isn't a "replay".
                    await store.ForgetDeliveryAsync(MailgunDeliveries, token, CancellationToken.None);
                    throw;
                }
            }

            case InboundEmailFormat.Ses:
                return await SesAsync(request, settings, ct);

            default:
                return (HookAnswer.NotFound, "off");
        }
    }

    private static (HookAnswer, string) Refused() => (HookAnswer.NotFound, "refused");

    /// <summary>
    /// The <c>ses</c> format: an SNS message for the configured topic, fresh, signed (SignatureVersion 2) by a
    /// certificate from SNS's certificate file in the topic's region. The cheap checks come before any fetch. A subscription to the topic is confirmed;
    /// a notification carries SES's, whose <c>content</c> is the raw message. Its <c>MessageId</c> is recorded once the
    /// message is handled, so SNS's retries of a failed delivery still arrive, and a replay asks for nothing.
    /// </summary>
    private async Task<(HookAnswer, string)> SesAsync(InboundEmailRequest request, InboundEmailOptions settings, CancellationToken ct)
    {
        var message = SnsMessage.TryParse(request.Body.Span);
        if (message is null || message.TopicArn != settings.SnsTopicArn?.Trim() || message.SignatureVersion != "2"
            || !message.IsFresh(request.ReceivedAt)
            || SnsHosts.ParseCertificateUrl(message.SigningCertUrl, message.TopicArn) is not { } certificateUrl)
            return Refused();
        Uri? subscribeUrl = null;
        if (message.Type == SnsMessage.SubscriptionConfirmation
            && (subscribeUrl = SnsHosts.ParseInRegion(message.SubscribeUrl, message.TopicArn)) is null)
            return Refused();

        using var certificate = await sns.GetCertificateAsync(certificateUrl, ct);
        if (certificate is null || !message.IsSignedBy(certificate, request.ReceivedAt))
            return Refused();

        switch (message.Type)
        {
            case SnsMessage.SubscriptionConfirmation:
                return await sns.ConfirmSubscriptionAsync(subscribeUrl!, ct)
                    ? (HookAnswer.Accepted, "subscription confirmed")
                    : (HookAnswer.Failed, "subscription not confirmed");
            case SnsMessage.UnsubscribeConfirmation:
                return (HookAnswer.Accepted, "unsubscribed");
        }

        if (await store.HasDeliveryAsync(SesDeliveries, message.MessageId, ct))
            return (HookAnswer.Accepted, "replayed");
        var result = await DeliverAsync(() => SesMail(message.Message, settings.MaxAttachmentBytes), request, ct);
        await deliveries.TryRecordDeliveryAsync(SesDeliveries, message.MessageId, request.ReceivedAt.UtcDateTime, ct);
        return result;
    }

    /// <summary>SES's notification: its raw message, with SES's verdicts and envelope recipients added.</summary>
    private InboundMail SesMail(string notification, int maxAttachmentBytes)
    {
        var ses = SesNotification.Parse(notification);
        var mail = parser.ParseMime(ses.Content, maxAttachmentBytes);
        return mail with { Recipients = [.. ses.Recipients, .. mail.Recipients], Spam = mail.Spam || ses.Spam };
    }

    /// <summary>Reads the message (a delivery that can't be read is accepted and dropped), then delivers it.</summary>
    private async Task<(HookAnswer, string)> DeliverAsync(Func<InboundMail> parse, InboundEmailRequest request, CancellationToken ct)
    {
        InboundMail mail;
        try
        {
            mail = parse();
        }
        catch (InboundMailFormatException ex)
        {
            logger.LogInformation("An inbound delivery couldn't be read: {Reason}", ex.Message);
            return (HookAnswer.Accepted, "unreadable");
        }
        return (HookAnswer.Accepted, await DeliverAsync(mail, request.Body.Length, request.ReceivedAt.UtcDateTime, ct));
    }

    /// <summary>
    /// C40.3 steps 2 to 6, for each source a recipient names. Returns the outcome, for the log. The cheap checks (the
    /// address, the sender, the day's cap, a Message-ID already stored) come before any conversion: the HTML is converted
    /// once for every source (first, when there's no Message-ID, since the body is then what repeats are known by), and
    /// attachments (PDFs among them) are read only for a message that will be stored.
    /// </summary>
    private async Task<string> DeliverAsync(InboundMail mail, int rawBytes, DateTime now, CancellationToken ct)
    {
        if (mail.Spam)
            return "spam";
        var template = options.Value.Template;
        var hashes = mail.Recipients
            .Take(MaxRecipients)
            .Select(template.TokenOf)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Select(InboundAddressTemplate.Hash)
            .ToList();
        if (hashes.Count == 0)
            return "no address";
        var addresses = await store.FindAddressesAsync(hashes, ct);
        if (addresses.Count == 0)
            return "unknown address";

        string? body = null;
        var built = new Dictionary<bool, InboundMessageContent>();
        var outcomes = new List<string>();
        foreach (var address in addresses)
        {
            var source = await sources.GetByIdAsync(address.SourceId, ct);
            if (source is not { ConnectorType: ConnectorType.InboundEmail } || !await WorkspaceAllowsAsync(source, ct))
            {
                outcomes.Add("gone");
                continue;
            }
            var settings = InboundEmailSettings.For(source);
            if (!settings.Allows(mail.FromAddress))
            {
                outcomes.Add("sender not allowed");
                continue;
            }
            if (await store.CountReceivedSinceAsync(source.Id, now.AddDays(-1), ct) >= options.Value.MaxMessagesPerSourcePerDay)
            {
                outcomes.Add("daily cap");
                continue;
            }
            var hash = InboundMessageBuilder.MessageIdHashOf(mail)
                       ?? InboundMessageBuilder.MessageIdHash(null, body ??= await builder.BodyAsync(mail, ct));
            if (await store.HasMessageAsync(source.Id, hash, ct))
            {
                outcomes.Add("duplicate");
                continue;
            }
            if (!built.TryGetValue(settings.Attachments, out var content))
                built[settings.Attachments] = content =
                    await builder.BuildAsync(mail, body ??= await builder.BodyAsync(mail, ct), settings.Attachments, rawBytes, ct);
            if (!await store.TryAddMessageAsync(content.For(source.Id, now), ct))
            {
                outcomes.Add("duplicate");
                continue;
            }
            await checks.RequestAsync(source.Id, TriggerType.Webhook, null, ct);
            logger.LogInformation("Inbound message stored for source {SourceId}", source.Id);
            outcomes.Add("stored");
        }
        return string.Join(", ", outcomes);
    }

    /// <summary>
    /// The source's workspace still exists and its plan includes Arxtic. (It needs no <c>source_hooks</c>: the address is
    /// the connector itself, not a hook.)
    /// </summary>
    private async Task<bool> WorkspaceAllowsAsync(Source source, CancellationToken ct)
    {
        var project = await projects.GetByIdAsync(source.ProjectId, ct);
        var workspace = project is null ? null : await workspaces.GetByIdAsync(project.WorkspaceId, ct);
        return workspace is { IsDeleted: false } && workspace.PlanAt(clock).Included;
    }
}
