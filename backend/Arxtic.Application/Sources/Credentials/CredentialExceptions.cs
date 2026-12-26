using Arxtic.Application.Common;
using Arxtic.Application.Connectors;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Sources.Credentials;

// CONTRACTS C31.5 and C33.7. Each message is what a failed check records, so it never holds a token, a provider's
// raw answer or a URL with its query string. On a route they answer as problems.

/// <summary>The project has no credential for the provider: 422 <c>credential-missing</c>.</summary>
public sealed class CredentialMissingException(ConnectorType provider) : ProblemException(
    "credential-missing", 422, "Not connected", $"Connect {ConnectorProviders.NameOf(provider)} in this project's sources.")
{
    public ConnectorType Provider { get; } = provider;
}

/// <summary>
/// The provider refused a pasted token, or the account can't read what a source's settings name: 422
/// <c>credential-rejected</c>. An account that stopped working is the shared packages' 409 <c>connect-again</c>.
/// </summary>
/// <param name="connecting">A pasted token refused when the project had none for the provider: "Couldn't connect X: …"
/// rather than "Reconnect X: …".</param>
public sealed class CredentialRejectedException(ConnectorType provider, string reason, bool connecting = false) : ProblemException(
    "credential-rejected", 422, "Credential rejected",
    $"{(connecting ? "Couldn't connect" : "Reconnect")} {ConnectorProviders.NameOf(provider)}: {Clean(reason)}.")
{
    public ConnectorType Provider { get; } = provider;

    public string Reason { get; } = Clean(reason);

    private static string Clean(string reason)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? "the provider refused it" : reason.Trim().TrimEnd('.');
        return text.Length > 300 ? text[..300] : text;
    }
}

/// <summary>The provider's OAuth client ID and secret aren't set on this server: 503 <c>connector-not-configured</c>.</summary>
public sealed class ConnectorNotConfiguredException(ConnectorType provider) : ProblemException(
    "connector-not-configured", 503, "Connector not set up",
    $"{ConnectorProviders.NameOf(provider)} sign-in isn't set up on this server.")
{
    public ConnectorType Provider { get; } = provider;
}

/// <summary>
/// The provider doesn't connect this way: a pasted token for an OAuth-only provider, or OAuth for one that only takes
/// a token. 422 <c>credential-kind-not-allowed</c>.
/// </summary>
public sealed class CredentialKindNotAllowedException(ConnectorType provider, CredentialKind kind) : ProblemException(
    "credential-kind-not-allowed", 422, "Not a way to connect this provider",
    kind == CredentialKind.Token
        ? $"{ConnectorProviders.NameOf(provider)} connects through its sign-in, not a pasted token."
        : $"{ConnectorProviders.NameOf(provider)} connects with a pasted token on this server.")
{
    public ConnectorType Provider { get; } = provider;
}
