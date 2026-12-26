using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>The one provider format this server accepts on <c>POST /api/hooks/email</c> (CONTRACTS C40.2).</summary>
public enum InboundEmailFormat { Postmark, Mailgun, Ses, Mime }

/// <summary>
/// The <c>Sources:InboundEmail</c> settings (docs/configuration.md, CONTRACTS C40.1). Inbound email is off until
/// <see cref="Format"/> is set; then <see cref="AddressTemplate"/> and the format's secret (or SNS topic) are required,
/// and startup refuses an incomplete set. Empty values count as unset.
/// </summary>
public sealed partial class InboundEmailOptions
{
    public const string SectionName = "Sources:InboundEmail";

    /// <summary>The placeholder in <see cref="AddressTemplate"/> that each source's token replaces.</summary>
    public const string TokenPlaceholder = "{token}";

    public const int MinMessageBytes = 64 * 1024;
    public const int MaxMessageBytesLimit = 25 * 1024 * 1024;
    public const int MinSecretLength = 16;

    /// <summary>
    /// The addresses sources get: <c>{token}</c> exactly once, in the local part. <c>{token}@in.example.org</c> (a
    /// domain whose MX points at the mail provider) or <c>arxtic+{token}@example.org</c> (plus-addressing).
    /// </summary>
    public string? AddressTemplate { get; set; }

    /// <summary><c>postmark</c>, <c>mailgun</c>, <c>ses</c> or <c>mime</c>; empty (the default) turns inbound email off.</summary>
    public string? Format { get; set; }

    /// <summary>Postmark's Basic auth password, or the <c>mime</c> format's bearer secret.</summary>
    public string? Secret { get; set; }

    /// <summary>Mailgun's HTTP webhook signing key (the <c>mailgun</c> format).</summary>
    public string? MailgunSigningKey { get; set; }

    /// <summary>The SNS topic SES publishes to (the <c>ses</c> format); every other topic is refused.</summary>
    public string? SnsTopicArn { get; set; }

    /// <summary>Largest request body read on the route (the message as the provider posts it); larger is 413.</summary>
    public int MaxMessageBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Most attachments recorded per message.</summary>
    public int MaxAttachments { get; set; } = 5;

    /// <summary>Largest attachment whose text is read; a larger one is listed by name, type and size only.</summary>
    public int MaxAttachmentBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Most messages kept per source; older ones are pruned daily.</summary>
    public int MaxMessagesPerSource { get; set; } = 200;

    /// <summary>Most messages stored per source in a day; more are dropped.</summary>
    public int MaxMessagesPerSourcePerDay { get; set; } = 500;

    /// <summary>Whether inbound email is on: a format is set (startup has checked the rest).</summary>
    public bool Enabled => ParsedFormat is not null;

    /// <summary>The format, or null when none (or an unknown one) is set.</summary>
    public InboundEmailFormat? ParsedFormat =>
        string.IsNullOrWhiteSpace(Format) ? null : Format.Trim().ToLowerInvariant() switch
        {
            "postmark" => InboundEmailFormat.Postmark,
            "mailgun" => InboundEmailFormat.Mailgun,
            "ses" => InboundEmailFormat.Ses,
            "mime" => InboundEmailFormat.Mime,
            _ => null
        };

    /// <summary>The parsed template; only while <see cref="Enabled"/> (startup checked it).</summary>
    public InboundAddressTemplate Template => InboundAddressTemplate.Parse(AddressTemplate!);

    /// <summary>
    /// <c>arn:aws:sns:&lt;region&gt;:&lt;account&gt;:&lt;topic&gt;</c>, or GovCloud's <c>arn:aws-us-gov:…</c>: the partitions whose
    /// SNS hosts are <c>sns.&lt;region&gt;.amazonaws.com</c>. China's (<c>.amazonaws.com.cn</c>) isn't supported.
    /// </summary>
    [GeneratedRegex(@"^arn:aws(-us-gov)?:sns:[a-z0-9-]+:\d{12}:[A-Za-z0-9_-]{1,256}(\.fifo)?$")]
    internal static partial Regex TopicArnPattern();
}

public sealed class InboundEmailOptionsValidator : IValidateOptions<InboundEmailOptions>
{
    public ValidateOptionsResult Validate(string? name, InboundEmailOptions options)
    {
        var errors = new List<string>();
        if (options.MaxMessageBytes is < InboundEmailOptions.MinMessageBytes or > InboundEmailOptions.MaxMessageBytesLimit)
            errors.Add($"Sources:InboundEmail:MaxMessageBytes must be between {InboundEmailOptions.MinMessageBytes} (64 KiB) and {InboundEmailOptions.MaxMessageBytesLimit} (25 MiB).");
        if (options.MaxAttachments is < 0 or > 20)
            errors.Add("Sources:InboundEmail:MaxAttachments must be between 0 and 20.");
        if (options.MaxAttachmentBytes < 1024 || options.MaxAttachmentBytes > options.MaxMessageBytes)
            errors.Add("Sources:InboundEmail:MaxAttachmentBytes must be between 1024 and Sources:InboundEmail:MaxMessageBytes.");
        if (options.MaxMessagesPerSource is < 1 or > 1000)
            errors.Add("Sources:InboundEmail:MaxMessagesPerSource must be between 1 and 1000.");
        if (options.MaxMessagesPerSourcePerDay is < 1 or > 100_000)
            errors.Add("Sources:InboundEmail:MaxMessagesPerSourcePerDay must be between 1 and 100000.");

        if (string.IsNullOrWhiteSpace(options.Format))
            return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);

        // A format chosen explicitly needs everything it uses.
        if (options.ParsedFormat is not { } format)
        {
            errors.Add("Sources:InboundEmail:Format must be postmark, mailgun, ses or mime (or empty, to turn inbound email off).");
            return ValidateOptionsResult.Fail(errors);
        }
        if (string.IsNullOrWhiteSpace(options.AddressTemplate))
            errors.Add("Sources:InboundEmail:AddressTemplate is required when Sources:InboundEmail:Format is set, e.g. {token}@in.example.org.");
        else if (InboundAddressTemplate.Problem(options.AddressTemplate) is { } problem)
            errors.Add($"Sources:InboundEmail:AddressTemplate {problem}");

        switch (format)
        {
            case InboundEmailFormat.Postmark or InboundEmailFormat.Mime when (options.Secret?.Trim().Length ?? 0) < InboundEmailOptions.MinSecretLength:
                errors.Add($"Sources:InboundEmail:Secret (at least {InboundEmailOptions.MinSecretLength} characters) is required for the {format.ToString().ToLowerInvariant()} format.");
                break;
            case InboundEmailFormat.Mailgun when string.IsNullOrWhiteSpace(options.MailgunSigningKey):
                errors.Add("Sources:InboundEmail:MailgunSigningKey is required for the mailgun format.");
                break;
            case InboundEmailFormat.Ses when string.IsNullOrWhiteSpace(options.SnsTopicArn):
                errors.Add("Sources:InboundEmail:SnsTopicArn is required for the ses format.");
                break;
            case InboundEmailFormat.Ses when !InboundEmailOptions.TopicArnPattern().IsMatch(options.SnsTopicArn!.Trim()):
                errors.Add("Sources:InboundEmail:SnsTopicArn must be an SNS topic ARN (arn:aws:sns:<region>:<account>:<topic>).");
                break;
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
