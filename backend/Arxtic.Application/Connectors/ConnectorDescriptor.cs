using Arxtic.Domain.Sources;

namespace Arxtic.Application.Connectors;

/// <summary>
/// A connector's catalog entry (CONTRACTS C31.2, C31.4), computed from the server's settings: what the sources UI shows
/// and asks for, how it signs in and which hooks it takes. Served by <c>GET /api/connectors</c>.
/// </summary>
/// <param name="CredentialProvider">The provider slug of the credential it reads (C31.1), or null when it needs none.</param>
/// <param name="CredentialKinds">
/// What can connect it on this server, and the connect dialog offers every one listed: <c>Token</c> when it takes a
/// pasted token, <c>OAuth</c> only while its OAuth client is configured, <c>GitHubApp</c> only while the GitHub App is.
/// </param>
/// <param name="HookModes">The per-source hook modes it allows besides Token (C34.3).</param>
/// <param name="AppHook">Whether an app-wide hook covers it (the GitHub App, the Slack app).</param>
/// <param name="ListsItems">Whether it lists items, so Add new items can use it.</param>
/// <param name="Available">False when a server setting it needs is missing.</param>
public sealed record ConnectorDescriptor(
    ConnectorType Type,
    string Label,
    ConnectorGroup Group,
    string? CredentialProvider,
    CredentialNeed Credential,
    IReadOnlyList<CredentialKind> CredentialKinds,
    IReadOnlyList<ConfigField> Fields,
    IReadOnlyList<HookMode> HookModes,
    bool AppHook,
    bool ListsItems,
    CheckInterval DefaultInterval,
    bool Available);

/// <summary>
/// One setting in a source's <c>connectionConfig</c>, so a generic form can ask for it. Never a secret: new connectors
/// keep their tokens in credentials (C33).
/// </summary>
/// <param name="Options">A Select's choices.</param>
/// <param name="MaxLength">The longest value; for a StringList, the longest entry.</param>
/// <param name="Min">A Number's smallest value.</param>
/// <param name="Max">A Number's largest value; for a StringList, the most entries.</param>
/// <param name="ShowWhen">
/// Shown, and sent, only while another field has a value, as <c>key=value</c> only (<c>mode=database</c>); a Boolean
/// field compares as <c>true</c> or <c>false</c>.
/// </param>
public sealed record ConfigField(
    string Key,
    string Label,
    ConfigFieldKind Kind,
    bool Required,
    string? Help = null,
    string? Placeholder = null,
    IReadOnlyList<string>? Options = null,
    int? MaxLength = null,
    int? Min = null,
    int? Max = null,
    string? ShowWhen = null);

public enum ConnectorGroup { Web, Code, Files, Docs, Chat, Issues, Email }

public enum CredentialNeed { None, Optional, Required }

public enum ConfigFieldKind { Text, Url, Textarea, Number, Select, Boolean, StringList, Json }
