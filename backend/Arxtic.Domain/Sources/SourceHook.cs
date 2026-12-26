using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Sources;

/// <summary>
/// A source's optional "check now" hook (CONTRACTS C34.1): a public <see cref="HookId"/> in the URL and a secret
/// stored encrypted (C33.2), since verifying a signature needs the secret itself.
/// One per source; deleting the source deletes it.
/// </summary>
public class SourceHook
{
    /// <summary>base64url of 16 random bytes.</summary>
    public const int HookIdChars = 22;

    /// <summary><see cref="LastReceivedAt"/> and <see cref="LastAcceptedAt"/> are written at most this often.</summary>
    public static readonly TimeSpan ActivityResolution = TimeSpan.FromMinutes(1);

    public Guid SourceId { get; private set; }
    public string HookId { get; private set; } = string.Empty;
    public HookMode Mode { get; private set; }

    /// <summary>
    /// The encrypted secret. Token, GitHub and Jira modes: Arxtic's secret. Linear: Linear's signing secret,
    /// pasted by a person.
    /// </summary>
    public string SecretCiphertext { get; private set; } = string.Empty;

    public bool Enabled { get; private set; } = true;
    public Guid? CreatedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }

    /// <summary>When the hook ID and secret were last replaced; its creation until then.</summary>
    public DateTime RotatedAt { get; private set; }

    public DateTime? LastReceivedAt { get; private set; }
    public DateTime? LastAcceptedAt { get; private set; }

    private SourceHook() { } // For EF Core

    public SourceHook(Guid sourceId, string hookId, HookMode mode, string secretCiphertext, bool enabled, Guid? createdByUserId, DateTime now)
    {
        if (sourceId == Guid.Empty)
            throw new ArgumentException("Source id is required", nameof(sourceId));
        if (!Enum.IsDefined(mode))
            throw new RuleException(400, "Unknown hook mode");

        SourceId = sourceId;
        Mode = mode;
        Enabled = enabled;
        CreatedByUserId = createdByUserId;
        CreatedAt = now;
        SetIdAndSecret(hookId, secretCiphertext);
        RotatedAt = now;
    }

    /// <summary>A new hook ID and secret; the old ones stop at once.</summary>
    public void Rotate(string hookId, string secretCiphertext, DateTime now)
    {
        SetIdAndSecret(hookId, secretCiphertext);
        RotatedAt = now;
    }

    /// <summary>Changes the mode and whether it's on. A null <paramref name="secretCiphertext"/> keeps the secret.</summary>
    public void Configure(HookMode mode, bool enabled, string? secretCiphertext)
    {
        if (!Enum.IsDefined(mode))
            throw new RuleException(400, "Unknown hook mode");

        Mode = mode;
        Enabled = enabled;
        if (secretCiphertext is not null)
            SetIdAndSecret(HookId, secretCiphertext);
    }

    private void SetIdAndSecret(string hookId, string secretCiphertext)
    {
        if (string.IsNullOrEmpty(hookId) || hookId.Length != HookIdChars)
            throw new ArgumentException($"A hook id is {HookIdChars} characters", nameof(hookId));
        if (string.IsNullOrEmpty(secretCiphertext))
            throw new ArgumentException("The encrypted secret is required", nameof(secretCiphertext));

        HookId = hookId;
        SecretCiphertext = secretCiphertext;
    }
}

/// <summary>
/// A delivery a provider already sent (CONTRACTS C34.1): a replayed delivery key is accepted and ignored. Pruned after
/// <see cref="Retention"/>.
/// </summary>
public class HookDelivery
{
    public const int MaxProviderChars = 40;
    public const int MaxDeliveryKeyChars = 200;
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    public string Provider { get; private set; } = string.Empty;
    public string DeliveryKey { get; private set; } = string.Empty;
    public DateTime ReceivedAt { get; private set; }

    private HookDelivery() { } // For EF Core

    /// <param name="provider">Whose key it is: <c>github</c>, <c>jira</c>, <c>linear</c>, <c>slack</c>, <c>mailgun</c> and so on.</param>
    /// <param name="deliveryKey">The provider's delivery ID.</param>
    public HookDelivery(string provider, string deliveryKey, DateTime receivedAt)
    {
        if (string.IsNullOrWhiteSpace(provider) || provider.Length > MaxProviderChars)
            throw new RuleException(400, $"A provider is 1 to {MaxProviderChars} characters");
        if (string.IsNullOrEmpty(deliveryKey) || deliveryKey.Length > MaxDeliveryKeyChars)
            throw new RuleException(400, $"A delivery key is 1 to {MaxDeliveryKeyChars} characters");

        Provider = provider;
        DeliveryKey = deliveryKey;
        ReceivedAt = receivedAt;
    }
}
