using System.Text.Json;
using Arxtic.Domain.Sources;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>
/// An InboundEmail source's <c>connectionConfig</c> (CONTRACTS C40.1):
/// <c>{"allowedSenders": ["alice@example.org", "@example.org"], "windowDays": 30, "maxMessages": 50, "attachments": true}</c>,
/// every key optional. With no <c>allowedSenders</c>, anyone who knows the address can send.
/// </summary>
public sealed record InboundEmailSettings(IReadOnlyList<string> AllowedSenders, int WindowDays, int MaxMessages, bool Attachments)
{
    public const int MaxAllowedSenders = 50;
    public const int MaxSenderLength = 254;
    public const int DefaultWindowDays = 30;
    public const int MaxWindowDays = 365;
    public const int DefaultMaxMessages = 50;

    /// <summary>A snapshot keeps at most 200 items (C10).</summary>
    public const int MaxMaxMessages = 200;

    public static InboundEmailSettings Default { get; } = new([], DefaultWindowDays, DefaultMaxMessages, true);

    /// <summary>The settings, or the defaults for anything missing; null with <paramref name="problem"/> when they're unusable.</summary>
    public static InboundEmailSettings? TryParse(string? connectionConfig, out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(connectionConfig))
            return Default;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(connectionConfig);
        }
        catch (JsonException)
        {
            problem = "The settings must be a JSON object.";
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                problem = "The settings must be a JSON object.";
                return null;
            }

            var senders = new List<string>();
            if (root.TryGetProperty("allowedSenders", out var list) && list.ValueKind != JsonValueKind.Null)
            {
                if (list.ValueKind != JsonValueKind.Array)
                {
                    problem = "allowedSenders must be a list of addresses (alice@example.org) or domains (@example.org).";
                    return null;
                }
                foreach (var entry in list.EnumerateArray())
                {
                    var sender = entry.ValueKind == JsonValueKind.String ? entry.GetString()!.Trim().ToLowerInvariant() : null;
                    if (sender is null || !IsSenderPattern(sender))
                    {
                        problem = "allowedSenders must be a list of addresses (alice@example.org) or domains (@example.org).";
                        return null;
                    }
                    if (!senders.Contains(sender))
                        senders.Add(sender);
                }
                if (senders.Count > MaxAllowedSenders)
                {
                    problem = $"allowedSenders holds at most {MaxAllowedSenders} entries.";
                    return null;
                }
            }

            if (!Number(root, "windowDays", DefaultWindowDays, 1, MaxWindowDays, out var windowDays))
            {
                problem = $"windowDays must be a whole number from 1 to {MaxWindowDays}.";
                return null;
            }
            if (!Number(root, "maxMessages", DefaultMaxMessages, 1, MaxMaxMessages, out var maxMessages))
            {
                problem = $"maxMessages must be a whole number from 1 to {MaxMaxMessages}.";
                return null;
            }

            var attachments = true;
            if (root.TryGetProperty("attachments", out var read) && read.ValueKind != JsonValueKind.Null)
            {
                if (read.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    problem = "attachments must be true or false.";
                    return null;
                }
                attachments = read.GetBoolean();
            }
            return new InboundEmailSettings(senders, windowDays, maxMessages, attachments);
        }
    }

    /// <summary>The settings of <paramref name="source"/>; the defaults when they're unusable (validation refused those already).</summary>
    public static InboundEmailSettings For(Source source) => TryParse(source.ConnectionConfig, out _) ?? Default;

    /// <summary>Whether <paramref name="address"/> may send: any address with no list, else an exact address or its domain.</summary>
    public bool Allows(string? address)
    {
        if (AllowedSenders.Count == 0)
            return true;
        var value = address?.Trim().ToLowerInvariant();
        var at = value?.LastIndexOf('@') ?? -1;
        if (value is null || at <= 0)
            return false;
        var domain = value[at..];
        return AllowedSenders.Any(s => s == value || s == domain);
    }

    private static bool IsSenderPattern(string value)
    {
        if (value.Length is 0 or > MaxSenderLength || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or ',' or ';'))
            return false;
        var at = value.IndexOf('@');
        if (at < 0 || at != value.LastIndexOf('@'))
            return false;
        var domain = value[(at + 1)..];
        return domain.Length > 0 && domain.Contains('.') && !domain.StartsWith('.') && !domain.EndsWith('.');
    }

    private static bool Number(JsonElement root, string name, int fallback, int min, int max, out int value)
    {
        value = fallback;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value))
            return value >= min && value <= max;
        // The generic form may send a number as text.
        return element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), out value) && value >= min && value <= max;
    }
}
