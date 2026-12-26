using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Common;
using Arxtic.Application.Connectors;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime;

namespace Arxtic.Application.Sources;

/// <summary>
/// The secrets in a source's settings, such as a GitHub token or the headers of an API. What counts as one is what the API never
/// returns (<see cref="ConnectionConfigRedactor"/>). They are stored encrypted for that source (CONTRACTS C33.2), and everything else in
/// the settings as it is.
/// </summary>
public static class SourceSecrets
{
    /// <summary><paramref name="settings"/> as they are stored. Text that people upload or type is content, which has no secrets.</summary>
    public static string? SealSettings(this AppSecret app, Source source, string? settings) => source.ConnectorType.HoldsItsContent()
        ? settings
        : ConnectionConfigRedactor.ChangeSecrets(settings, (_, secret) => app.Seal(StoredSecrets.SourceSetting, source.Id, secret.ToJsonString()));

    /// <summary>The source's settings with its secrets, to compare or change them. One that can't be read any more is left out.</summary>
    public static string? OpenSettings(this AppSecret app, Source source) => app.OpenSettings(source, out _);

    /// <summary>The source's settings with its secrets, to read the source.</summary>
    /// <exception cref="SourceReadException">One can't be read any more.</exception>
    public static string? OpenSettingsToRead(this AppSecret app, Source source) => app.OpenSettings(source, out var lost) is var settings && lost.Count == 0
        ? settings
        : throw new SourceReadException($"The saved {string.Join(", ", lost)} can't be read any more. Enter it again in the source's settings.");

    private static string? OpenSettings(this AppSecret app, Source source, out List<string> lost)
    {
        List<string> unread = [];
        lost = unread;
        return source.ConnectorType.HoldsItsContent() ? source.ConnectionConfig : ConnectionConfigRedactor.ChangeSecrets(source.ConnectionConfig, (key, stored) =>
        {
            if (stored.GetValueKind() == JsonValueKind.String && app.Open(StoredSecrets.SourceSetting, source.Id, stored.GetValue<string>()) is { } secret)
                return JsonNode.Parse(secret);
            unread.Add(key);
            return null;
        });
    }
}
