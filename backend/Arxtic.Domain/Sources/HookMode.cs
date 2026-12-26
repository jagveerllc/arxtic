namespace Arxtic.Domain.Sources;

/// <summary>
/// How a source's hook proves a request is genuine (CONTRACTS C34.3). Stored as a string. Token is allowed for every
/// connector; a connector's catalog entry lists the other modes it allows.
/// </summary>
public enum HookMode
{
    /// <summary>Arxtic's secret as a bearer token, in <c>X-Arxtic-Hook-Token</c>, or in the path.</summary>
    Token,

    /// <summary><c>X-Hub-Signature-256</c> over the body, with Arxtic's secret.</summary>
    GitHub,

    /// <summary><c>X-Hub-Signature</c> (sha256) over the body, with Arxtic's secret pasted into Jira.</summary>
    Jira,

    /// <summary><c>Linear-Signature</c> over the body, with Linear's signing secret pasted into Arxtic.</summary>
    Linear
}
