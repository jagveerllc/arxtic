namespace Arxtic.Domain.Sources;

/// <summary>How a project's credential was made (CONTRACTS C33.3).</summary>
public enum CredentialKind
{
    /// <summary>A pasted token: a Notion integration token, a Slack bot token, a Jira or Linear API key.</summary>
    Token,

    /// <summary>An OAuth sign-in, with an access token and usually a refresh token.</summary>
    OAuth,

    /// <summary>A GitHub App installation: no stored secret, tokens are minted per check (C35.3).</summary>
    GitHubApp
}

/// <summary>Whether a credential can be used (CONTRACTS C33.3).</summary>
public enum CredentialStatus
{
    Active,

    /// <summary>The provider stopped accepting it, or the GitHub App was uninstalled: someone has to connect it again.</summary>
    NeedsReconnect
}
