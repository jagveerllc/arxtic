using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Linear;

/// <summary>
/// <c>Sources:Linear</c> (CONTRACTS C39.2): the optional OAuth client and Linear's URLs. Linear sources work with a
/// pasted API key and nothing set here; the client ID and secret add "Sign in with Linear". An empty value counts as
/// unset, so compose's empty pass-throughs keep the defaults.
/// </summary>
public sealed class LinearOptions
{
    public const string SectionName = "Sources:Linear";

    public const string DefaultApiBaseUrl = "https://api.linear.app";
    public const string DefaultAuthorizeUrl = "https://linear.app/oauth/authorize";

    public string? ClientId { get; set; }

    /// <summary>A secret.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>GraphQL (<c>/graphql</c>) and the OAuth token and revocation endpoints (<c>/oauth/*</c>), server-side.</summary>
    public string? ApiBaseUrl { get; set; }

    /// <summary>Where the browser signs in (browser-facing).</summary>
    public string? AuthorizeUrl { get; set; }

    /// <summary>Both the client ID and secret are set.</summary>
    public bool Configured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public string Api => string.IsNullOrWhiteSpace(ApiBaseUrl) ? DefaultApiBaseUrl : ApiBaseUrl.Trim().TrimEnd('/');

    public string Authorize => string.IsNullOrWhiteSpace(AuthorizeUrl) ? DefaultAuthorizeUrl : AuthorizeUrl.Trim();

    public string GraphQl => $"{Api}/graphql";
}

/// <summary>
/// Startup checks for <see cref="LinearOptions"/>: the client ID and secret together or not at all, its URLs.
/// </summary>
public sealed class LinearOptionsValidator(IOptions<OutboundOptions> outbound) : IValidateOptions<LinearOptions>
{
    public ValidateOptionsResult Validate(string? name, LinearOptions options)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ClientId) != string.IsNullOrWhiteSpace(options.ClientSecret))
            errors.Add("Sources:Linear:ClientId and Sources:Linear:ClientSecret must be set together, or neither.");

        errors.AddRange(SecretAddress.Check(outbound.Value,
            ("Sources:Linear:ApiBaseUrl", options.ApiBaseUrl), ("Sources:Linear:AuthorizeUrl", options.AuthorizeUrl)));

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
