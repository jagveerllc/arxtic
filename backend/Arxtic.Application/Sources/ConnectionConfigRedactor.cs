using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Common;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Sources;

/// <summary>
/// Removes credential material from connection config before it is returned to clients, and puts it back when a
/// client sends the settings it was given. They are stored encrypted (<see cref="SourceSecrets"/>).
/// Secret values are those under a known secret name (<c>token</c>, <c>apiKey</c>, ...) at any level, every
/// value under the top-level <c>headers</c> (API sources), since any header can carry a credential, and the keys in the
/// query of the source's address (<see cref="SourceLinks.ChangeKeys"/>), of which <see cref="Hidden"/> is shown.
/// </summary>
public static class ConnectionConfigRedactor
{
    private static readonly HashSet<string> SecretKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "token",
        "accessToken",
        "access_token",
        "apiKey",
        "api_key",
        "password",
        "secret",
        "authorization",
        "refreshToken",
        "refresh_token",
        "clientSecret",
        "client_secret"
    };

    /// <summary>Stored settings keep non-ASCII text as it is; they are never embedded in HTML.</summary>
    private static readonly JsonSerializerOptions StoredJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The top-level key under which an uploaded document (<see cref="ConnectorType.StaticDoc"/>) keeps its text, up
    /// to a few megabytes.
    /// </summary>
    public const string DocumentTextKey = "parsedContent";

    /// <summary>What an address has in place of a key in what is returned. Sent back, the saved key stays.</summary>
    public const string Hidden = "***";

    public static (string? Config, bool HasToken) Redact(string? raw) => Redact(raw, withoutDocumentText: false);

    /// <summary>
    /// <see cref="Redact(string?)"/>, and for an uploaded document also without its text (<see cref="DocumentTextKey"/>):
    /// no client reads it, and a source list would otherwise carry every upload's text. An update keeps the stored
    /// settings of an upload whatever it is sent, so a client that sends back what it was given loses nothing.
    /// </summary>
    public static (string? Config, bool HasToken) Redact(string? raw, ConnectorType type) =>
        Redact(raw, withoutDocumentText: type == ConnectorType.StaticDoc);

    private static (string? Config, bool HasToken) Redact(string? raw, bool withoutDocumentText)
    {
        if (!LooksLikeObject(raw))
            return (raw, false);
        if (ParseObject(raw) is not { } obj)
            return (null, false);

        try
        {
            var hasToken = RedactObject(obj, allSecret: false, topLevel: true);
            ChangeAddresses(obj, (_, _) => Hidden);
            if (withoutDocumentText)
            {
                foreach (var key in obj.Select(p => p.Key).Where(k => k.Equals(DocumentTextKey, StringComparison.OrdinalIgnoreCase)).ToList())
                    obj.Remove(key);
            }
            return (obj.ToJsonString(), hasToken);
        }
        catch (ArgumentException)
        {
            // Repeated keys (stored before they were refused): show nothing rather than risk a secret.
            return (null, false);
        }
    }

    /// <summary>
    /// Throws 400 <c>invalid-config</c> when an object in the settings, at any level, has two keys that differ
    /// only in case, or the same key twice: connectors read keys case-insensitively, so such settings could say
    /// one thing to the secret check and another to the request.
    /// </summary>
    public static void RequireDistinctKeys(string? raw)
    {
        if (!LooksLikeObject(raw))
            return;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw!);
        }
        catch (JsonException)
        {
            return; // Not JSON after all: the connector's own validation decides.
        }

        using (document)
            RequireDistinctKeys(document.RootElement, path: "");
    }

    private static void RequireDistinctKeys(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                RequireDistinctKeys(item, path);
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            var name = path.Length == 0 ? property.Name : $"{path}.{property.Name}";
            if (!seen.Add(property.Name))
                throw new InvalidConfigException($"The setting \"{name}\" appears more than once (keys can't differ only in case).");
            RequireDistinctKeys(property.Value, name);
        }
    }

    /// <summary>
    /// <paramref name="incoming"/> with the secret values of <paramref name="stored"/> that it leaves out put back, so
    /// a client can send back the redacted settings it was given without losing a token. A secret key that is present
    /// (even empty) in <paramref name="incoming"/> wins. Secrets are only put back when both settings have the same
    /// destination, as the connector reads them (<c>ISourceConnector.Destination</c>); otherwise the client must
    /// send them again, or a <see cref="SecretRequiredException"/> is thrown. A key in the address that is still
    /// <see cref="Hidden"/> then stays so, which <see cref="RequireNoneHidden"/> refuses. Non-JSON settings are returned
    /// as they are.
    /// </summary>
    public static string? KeepSecrets(string? incoming, string? stored, string? incomingDestination, string? storedDestination)
    {
        if (ParseObject(incoming) is not { } next || ParseObject(stored) is not { } previous)
            return incoming;

        var missing = new List<(JsonObject Target, string Key, JsonNode Value)>();
        CollectMissing(next, previous, allSecret: false, topLevel: true, missing);
        var hidden = HiddenKeys(next).Count > 0;
        if (missing.Count == 0 && !hidden)
            return incoming;

        if (incomingDestination is null || !string.Equals(incomingDestination, storedDestination, StringComparison.Ordinal))
            return missing.Count == 0 ? incoming : throw new SecretRequiredException(missing.Select(m => m.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        foreach (var (target, key, value) in missing)
            target[key] = value.DeepClone();
        if (hidden)
        {
            var saved = new List<(string Name, string Value)>();
            ChangeAddresses(previous, (name, value) =>
            {
                saved.Add((name, value));
                return value;
            });
            ChangeAddresses(next, (name, value) =>
            {
                if (value != Hidden || saved.FindIndex(s => s.Name == name) is not (>= 0 and var at))
                    return value;
                var kept = saved[at].Value;
                saved.RemoveAt(at);
                return kept;
            });
        }
        return next.ToJsonString(StoredJson);
    }

    /// <summary>The keys that an address in the settings has only as <see cref="Hidden"/>.</summary>
    public static IReadOnlyList<string> HiddenKeys(string? raw) => ParseObject(raw) is { } settings ? HiddenKeys(settings) : [];

    private static List<string> HiddenKeys(JsonObject settings)
    {
        var hidden = new List<string>();
        ChangeAddresses(settings, (name, value) =>
        {
            if (value == Hidden)
                hidden.Add(name);
            return value;
        });
        return hidden;
    }

    /// <summary>Throws 400 <c>invalid-config</c> when a key in the address is only <see cref="Hidden"/>: no saved one takes its place.</summary>
    public static void RequireNoneHidden(string? raw)
    {
        if (HiddenKeys(raw) is { Count: > 0 } hidden)
            throw new InvalidConfigException(
                $"The address has {Hidden} for {string.Join(", ", hidden)}. Enter the value: a saved one is kept only in its own source, and while the address has the same host.");
    }

    /// <summary>
    /// The settings with <paramref name="change"/> made to each secret that isn't empty, given its name; null leaves it out. Settings
    /// without any stay the same text.
    /// </summary>
    public static string? ChangeSecrets(string? raw, Func<string, JsonNode, JsonNode?> change)
    {
        if (ParseObject(raw) is not { } settings)
            return raw;
        var changed = Change(settings, allSecret: false, topLevel: true);
        changed |= ChangeAddresses(settings, (name, value) => change(name, JsonValue.Create(value))?.GetValue<string>() ?? "");
        return changed ? settings.ToJsonString(StoredJson) : raw;

        bool Change(JsonObject obj, bool allSecret, bool topLevel)
        {
            var changed = false;
            foreach (var (key, value) in obj.ToList())
            {
                if (!IsSecret(key, allSecret))
                {
                    changed |= value is JsonObject child && Change(child, allSecret: IsHeaders(key, topLevel), topLevel: false);
                    continue;
                }
                if (value is null || value.ToString() == "")
                    continue;
                if (change(key, value) is { } next)
                    obj[key] = next;
                else
                    obj.Remove(key);
                changed = true;
            }
            return changed;
        }
    }

    /// <summary>Whether two settings mean the same: equal JSON (ignoring property order and formatting), or equal text.</summary>
    public static bool SameSettings(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b);

        var left = ParseNode(a);
        var right = ParseNode(b);
        try
        {
            return left is not null && right is not null
                ? JsonNode.DeepEquals(left, right)
                : string.Equals(a, b, StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return string.Equals(a, b, StringComparison.Ordinal);
        }
    }

    private static bool IsSecret(string key, bool allSecret) =>
        allSecret || SecretKeys.Contains(key) || key.StartsWith("Metadata-", StringComparison.OrdinalIgnoreCase)
        || key.Equals("Host", StringComparison.OrdinalIgnoreCase);

    private static bool IsHeaders(string key, bool topLevel) =>
        topLevel && key.Equals("headers", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Makes <paramref name="change"/> to each key in the query of the address of a page, an API (<c>url</c>) or a feed
    /// (<c>feedUrl</c>), given its name. Returns whether any changed.
    /// </summary>
    private static bool ChangeAddresses(JsonObject settings, Func<string, string, string> change)
    {
        var changed = false;
        foreach (var (key, value) in settings.ToList())
        {
            if (!(key.Equals("url", StringComparison.OrdinalIgnoreCase) || key.Equals("feedUrl", StringComparison.OrdinalIgnoreCase))
                || value is not JsonValue text || !text.TryGetValue<string>(out var address))
                continue;
            var next = SourceLinks.ChangeKeys(address, change);
            if (next == address)
                continue;
            settings[key] = next;
            changed = true;
        }
        return changed;
    }

    private static bool RedactObject(JsonObject obj, bool allSecret, bool topLevel)
    {
        var hasToken = false;
        foreach (var key in obj.Select(p => p.Key).ToList())
        {
            if (IsSecret(key, allSecret))
            {
                if (obj[key] is not null && obj[key]!.ToString() != "")
                    hasToken = true;
                obj.Remove(key);
                continue;
            }

            if (obj[key] is JsonObject child)
                hasToken |= RedactObject(child, allSecret: IsHeaders(key, topLevel), topLevel: false);
        }

        return hasToken;
    }

    /// <summary>The secret values of <paramref name="previous"/> that <paramref name="next"/> leaves out entirely.</summary>
    private static void CollectMissing(
        JsonObject next, JsonObject previous, bool allSecret, bool topLevel,
        List<(JsonObject Target, string Key, JsonNode Value)> missing)
    {
        foreach (var (key, value) in previous)
        {
            var present = next.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
            if (IsSecret(key, allSecret))
            {
                if (present.Key is null && value is not null && value.ToString() != "")
                    missing.Add((next, key, value));
                continue;
            }

            if (value is not JsonObject child)
                continue;

            if (present.Value is JsonObject nextChild)
                CollectMissing(nextChild, child, allSecret: IsHeaders(key, topLevel), topLevel: false, missing);
            else if (present.Key is null && IsHeaders(key, topLevel) && child.Count > 0)
                missing.Add((next, key, child));
        }
    }

    private static bool LooksLikeObject(string? raw) => !string.IsNullOrWhiteSpace(raw) && raw.TrimStart().StartsWith('{');

    private static JsonObject? ParseObject(string? raw) => LooksLikeObject(raw) ? ParseNode(raw!) as JsonObject : null;

    private static JsonNode? ParseNode(string raw)
    {
        try
        {
            return JsonNode.Parse(raw);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>400 <c>invalid-config</c>: the connection settings repeat a key, or have keys that differ only in case.</summary>
public sealed class InvalidConfigException : ProblemException
{
    public InvalidConfigException(string detail)
        : base("invalid-config", 400, "Invalid connection settings", detail)
    {
    }
}

/// <summary>
/// 400 <c>secret-required</c>: the settings now point somewhere else (another host, or another repository), so
/// the saved secrets aren't carried over. Carries <c>keys</c>, the secret settings to send again.
/// </summary>
public sealed class SecretRequiredException : ProblemException
{
    public SecretRequiredException(IReadOnlyList<string> keys)
        : base(
            "secret-required",
            400,
            "Secret required",
            $"The source now points somewhere else, so its saved {string.Join(", ", keys)} must be entered again (or sent empty to remove).")
    {
        Keys = keys;
        Extensions = new Dictionary<string, object?> { ["keys"] = keys };
    }

    public IReadOnlyList<string> Keys { get; }
}
