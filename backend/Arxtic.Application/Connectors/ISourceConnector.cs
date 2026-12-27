using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Connectors;

/// <summary>
/// Fetches a source's content as text, using the cheapest change signal the source offers (an HTTP validator, a
/// commit SHA), and health-checks it.
/// </summary>
public interface ISourceConnector
{
    /// <summary>
    /// Fetches the source. With <paramref name="previous"/> (the validators of the last check that fetched content)
    /// the connector asks conditionally and answers <see cref="ConnectorFetch.NotModified"/> when its signal shows
    /// that nothing changed. Failures throw.
    /// </summary>
    Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken);

    /// <summary>
    /// What is wrong with <paramref name="connectionConfig"/> for this connector, or null when it is usable. A refusal
    /// clients tell apart is thrown instead, as a <c>ProblemException</c> (a web page's selector: 400
    /// <c>invalid-config</c>).
    /// </summary>
    string? ValidateConfig(string? connectionConfig) => null;

    /// <summary>
    /// Checked when a source is created or its settings change, after <see cref="ValidateConfig(string?)"/>: throws when
    /// the project's connected account may not read what the settings name (a GitHub repository outside the App
    /// connection's list, C35.2: <c>CredentialRejectedException</c>). A fetch checks again, so this is early feedback.
    /// </summary>
    Task ValidateAccessAsync(Guid projectId, string? connectionConfig, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Where the connector would send the settings' credentials, read exactly as the connector reads its settings
    /// (an origin such as <c>https://api.example.com:443</c>, or a GitHub <c>owner/repo</c>), or null when the
    /// settings have none. Hidden secrets are only carried over to settings with the same destination.
    /// </summary>
    string? Destination(string? connectionConfig) => null;

    /// <summary>
    /// This connector's catalog entry (CONTRACTS C31.4), computed from the server's settings: its fields, sign-in and
    /// hooks, and whether the server has what it needs.
    /// </summary>
    ConnectorDescriptor Describe() =>
        throw new NotSupportedException($"{GetType().Name} has no catalog entry.");

    /// <summary>The scheme, host and port of <paramref name="url"/>, or null when it isn't an absolute URL.</summary>
    public static string? Origin(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.IdnHost.ToLowerInvariant()}:{uri.Port}"
            : null;
}

/// <summary>
/// Validators from an earlier fetch: an HTTP <c>ETag</c> (or a connector's own token) and <c>Last-Modified</c>.
/// <paramref name="Hinted"/>: the source's hook reported a change (CONTRACTS C32), which a connector whose validator
/// can't see every change (Slack's newest message misses an edit of an older one) takes as a reason to read in full.
/// </summary>
public sealed record ConnectorValidators(string? ETag, string? LastModified, bool Hinted = false)
{
    public bool IsEmpty => string.IsNullOrEmpty(ETag) && string.IsNullOrEmpty(LastModified);
}

/// <summary>A connector's answer: new content, or <see cref="NotModified"/>.</summary>
public sealed record ConnectorFetch
{
    /// <summary>The source's change signal says nothing changed; <see cref="Text"/> is empty.</summary>
    public bool NotModified { get; init; }

    /// <summary>The content as Markdown or plain text, before normalization.</summary>
    public string Text { get; init; } = string.Empty;

    public string? ContentType { get; init; }

    public string? ETag { get; init; }

    public string? LastModified { get; init; }

    /// <summary>For a GitHub source: it was read without a token or an account (<see cref="Source.ReadOpenly"/>).</summary>
    public bool Openly { get; init; }

    /// <summary>The items the source lists (feed entries, releases), newest first; null when it has none.</summary>
    public IReadOnlyList<SourceItem>? Items { get; init; }

    public static ConnectorFetch Unmodified(string? etag = null, string? lastModified = null) =>
        new() { NotModified = true, ETag = etag, LastModified = lastModified };

    public static ConnectorFetch Content(
        string text,
        string? contentType,
        string? etag = null,
        string? lastModified = null,
        IReadOnlyList<SourceItem>? items = null) =>
        new() { Text = text, ContentType = contentType, ETag = etag, LastModified = lastModified, Items = items };
}
