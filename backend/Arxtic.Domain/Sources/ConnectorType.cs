namespace Arxtic.Domain.Sources;

/// <summary>
/// What a source reads. Stored as a string of at most 20 characters; new values go at the end (CONTRACTS C31.1).
/// </summary>
public enum ConnectorType
{
    StaticDoc,
    GitHub,
    Api,
    Rss,
    Manual,
    WebPage,
    GoogleDrive,
    Notion,
    Slack,
    Jira,
    Linear,
    InboundEmail,
    Confluence
}

public static class ConnectorTypes
{
    /// <summary>
    /// Whether a source of this kind holds its content itself: a note changes when it's edited, an upload never does, mail
    /// arrives by itself. There is nothing outside to check, to send hooks or to connect to again.
    /// </summary>
    public static bool HoldsItsContent(this ConnectorType type) =>
        type is ConnectorType.Manual or ConnectorType.StaticDoc or ConnectorType.InboundEmail;

    /// <summary>
    /// Whether the settings of a source of this kind are the text itself, of any length: a note or an uploaded document. They
    /// take the workspace's storage as a file does.
    /// </summary>
    public static bool KeepsText(this ConnectorType type) => type is ConnectorType.Manual or ConnectorType.StaticDoc;
}
