using System.Security.Cryptography;
using Arxtic.Application.Connectors;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.GitHub;

/// <summary>
/// The <c>GitHub</c> settings (CONTRACTS C35.1, docs/configuration.md#github): where GitHub is (its API, its OAuth
/// endpoints and its web pages, so GitHub Enterprise Server works too), and the optional GitHub App. Without the App,
/// GitHub sources read public repositories, or private ones with a token in their settings.
/// </summary>
public sealed class GitHubOptions
{
    public const string SectionName = "GitHub";

    /// <summary>The REST API, called by the server.</summary>
    public string ApiBaseUrl { get; set; } = "https://api.github.com";

    /// <summary>The web pages a browser opens: the App's install page.</summary>
    public string WebBaseUrl { get; set; } = "https://github.com";

    /// <summary>The OAuth endpoints the server calls (<c>login/oauth/access_token</c>).</summary>
    public string OAuthBaseUrl { get; set; } = "https://github.com";

    public GitHubAppOptions App { get; set; } = new();

    /// <summary><c>{ApiBaseUrl}/{path}</c>, without a doubled slash.</summary>
    public string Api(string path) => $"{ApiBaseUrl.TrimEnd('/')}/{path.TrimStart('/')}";

    public string Web(string path) => $"{WebBaseUrl.TrimEnd('/')}/{path.TrimStart('/')}";

    public string OAuth(string path) => $"{OAuthBaseUrl.TrimEnd('/')}/{path.TrimStart('/')}";
}

/// <summary>
/// The GitHub App (C35.1): all six settings, or none. With it, a project connects GitHub by installing the App on
/// chosen repositories, each check reads through a token for its one repository, and the App's webhook brings pushes.
/// </summary>
public sealed class GitHubAppOptions
{
    public string AppId { get; set; } = string.Empty;

    /// <summary>The App's URL name: <c>github.com/apps/&lt;slug&gt;</c>.</summary>
    public string Slug { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    /// <summary>Secret. Exchanges the installing person's code, to check the installation is theirs.</summary>
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>Secret. The App's RSA private key (PEM), which signs its JWTs.</summary>
    public string PrivateKey { get; set; } = string.Empty;

    /// <summary>Secret. Signs the App's webhook deliveries (<c>X-Hub-Signature-256</c>).</summary>
    public string WebhookSecret { get; set; } = string.Empty;

    private IEnumerable<string> Values => [AppId, Slug, ClientId, ClientSecret, PrivateKey, WebhookSecret];

    public bool Configured => Values.All(v => !string.IsNullOrWhiteSpace(v));

    public bool PartlySet => !Configured && Values.Any(v => !string.IsNullOrWhiteSpace(v));
}

/// <summary>
/// Fails startup on a partial App, an App ID that isn't a number, a slug GitHub wouldn't make, a private key that isn't
/// an RSA PEM, or a base URL that isn't usable (<see cref="SecretAddress"/>).
/// </summary>
public sealed class GitHubOptionsValidator(IOptions<OutboundOptions> outbound) : IValidateOptions<GitHubOptions>
{
    public ValidateOptionsResult Validate(string? name, GitHubOptions options)
    {
        var errors = new List<string>();
        errors.AddRange(SecretAddress.Check(outbound.Value,
            ("GitHub:ApiBaseUrl", options.ApiBaseUrl), ("GitHub:OAuthBaseUrl", options.OAuthBaseUrl), ("GitHub:WebBaseUrl", options.WebBaseUrl)));

        var app = options.App ?? new GitHubAppOptions();
        if (app.PartlySet)
            errors.Add("GitHub:App needs all six settings (AppId, Slug, ClientId, ClientSecret, PrivateKey, WebhookSecret), or none.");
        if (app.Configured)
        {
            if (!long.TryParse(app.AppId, out var id) || id <= 0)
                errors.Add("GitHub:App:AppId must be the App's numeric ID.");
            if (!System.Text.RegularExpressions.Regex.IsMatch(app.Slug, "^[a-z0-9][a-z0-9-]{0,99}$"))
                errors.Add("GitHub:App:Slug must be the App's URL name (lower-case letters, digits and '-').");
            if (GitHubAppKey.Describe(app.PrivateKey) is { } key)
                errors.Add(key);
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

/// <summary>The App's private key, read from its PEM (an <c>RSA PRIVATE KEY</c> as GitHub hands it out, or PKCS #8).</summary>
public static class GitHubAppKey
{
    /// <summary>The key; <see cref="CryptographicException"/> or <see cref="ArgumentException"/> when it isn't one.</summary>
    public static RSA Load(string pem)
    {
        var rsa = RSA.Create();
        try
        {
            // Environment variables and Secrets often turn the PEM's line breaks into "\n".
            rsa.ImportFromPem(pem.Replace("\\n", "\n").Trim());
            return rsa;
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }

    /// <summary>Why <paramref name="pem"/> isn't a usable key, or null when it is. Never includes the key.</summary>
    public static string? Describe(string pem)
    {
        try
        {
            using var rsa = Load(pem);
            // A public key imports too, and can't sign.
            rsa.ExportParameters(includePrivateParameters: true);
            return rsa.KeySize < 2048 ? "GitHub:App:PrivateKey must be an RSA key of at least 2048 bits." : null;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return "GitHub:App:PrivateKey must be the App's RSA private key in PEM form (-----BEGIN RSA PRIVATE KEY-----).";
        }
    }
}
