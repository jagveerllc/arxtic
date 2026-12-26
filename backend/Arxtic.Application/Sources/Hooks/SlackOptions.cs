using Arxtic.Application.Connectors;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// <c>Sources:Slack</c> (CONTRACTS C38): the optional "Add to Slack" OAuth client, the Slack app's signing secret
/// for its Events hook, and Slack's URLs. Nothing needs setting: a pasted bot token works with the defaults. OAuth stays
/// off until the client ID and secret are both set, and <c>POST /api/hooks/slack</c> until the signing secret is set (and
/// <c>Sources:Hooks:Enabled</c>). An empty value counts as unset, so compose's empty pass-throughs keep the defaults.
/// </summary>
public sealed class SlackOptions
{
    public const string SectionName = "Sources:Slack";

    public const string DefaultApiBaseUrl = "https://slack.com/api";
    public const string DefaultAuthorizeUrl = "https://slack.com/oauth/v2/authorize";

    public string? ClientId { get; set; }

    /// <summary>A secret.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>A secret: the Slack app's signing secret, which signs its Events API requests.</summary>
    public string? SigningSecret { get; set; }

    /// <summary>The Web API, its OAuth token exchange and <c>auth.revoke</c> (server-side).</summary>
    public string? ApiBaseUrl { get; set; }

    /// <summary>Where the browser installs the app (browser-facing).</summary>
    public string? AuthorizeUrl { get; set; }

    /// <summary>Both the client ID and secret are set.</summary>
    public bool Configured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    /// <summary>The signing secret is set, so the app's Events hook can verify requests.</summary>
    public bool HookConfigured => !string.IsNullOrWhiteSpace(SigningSecret);

    public string Api => string.IsNullOrWhiteSpace(ApiBaseUrl) ? DefaultApiBaseUrl : ApiBaseUrl.Trim().TrimEnd('/');

    public string Authorize => string.IsNullOrWhiteSpace(AuthorizeUrl) ? DefaultAuthorizeUrl : AuthorizeUrl.Trim();
}

/// <summary>
/// Startup checks for <see cref="SlackOptions"/>: the client ID and secret together or not at all, and usable addresses
/// (<see cref="SecretAddress"/>).
/// </summary>
public sealed class SlackOptionsValidator(IOptions<OutboundOptions> outbound) : IValidateOptions<SlackOptions>
{
    public ValidateOptionsResult Validate(string? name, SlackOptions options)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ClientId) != string.IsNullOrWhiteSpace(options.ClientSecret))
            errors.Add("Sources:Slack:ClientId and Sources:Slack:ClientSecret must be set together, or neither.");

        errors.AddRange(SecretAddress.Check(outbound.Value,
            ("Sources:Slack:ApiBaseUrl", options.ApiBaseUrl), ("Sources:Slack:AuthorizeUrl", options.AuthorizeUrl)));
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
