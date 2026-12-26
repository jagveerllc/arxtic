using System.Text.RegularExpressions;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Notion;

/// <summary>
/// <c>Sources:Notion</c> (CONTRACTS C37): the optional OAuth client, the API's URLs and the pinned
/// <c>Notion-Version</c>. Nothing needs setting: a pasted internal integration token works with the defaults, and
/// OAuth stays off until the client ID and secret are both set. An empty value counts as unset, so compose's empty
/// pass-throughs keep the defaults.
/// </summary>
public sealed partial class NotionOptions
{
    public const string SectionName = "Sources:Notion";

    public const string DefaultApiBaseUrl = "https://api.notion.com";
    public const string DefaultAuthorizeUrl = "https://api.notion.com/v1/oauth/authorize";

    /// <summary>
    /// The API version every request sends (the fixtures' README names its reference pages). On this version a
    /// database is read through its data source, and a query returns only the title unless it names the properties.
    /// </summary>
    public const string DefaultVersion = "2026-12-01";

    public string? ClientId { get; set; }

    /// <summary>A secret.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>The API and its OAuth token and revocation endpoints (server-side), without <c>/v1</c>.</summary>
    public string? ApiBaseUrl { get; set; }

    /// <summary>Where the browser signs in (browser-facing).</summary>
    public string? AuthorizeUrl { get; set; }

    /// <summary>The <c>Notion-Version</c> header, <c>YYYY-MM-DD</c>.</summary>
    public string? Version { get; set; }

    /// <summary>Both the client ID and secret are set.</summary>
    public bool Configured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    /// <summary>The API base without its trailing slash, or the default when unset.</summary>
    public string Api => string.IsNullOrWhiteSpace(ApiBaseUrl) ? DefaultApiBaseUrl : ApiBaseUrl.Trim().TrimEnd('/');

    public string Authorize => string.IsNullOrWhiteSpace(AuthorizeUrl) ? DefaultAuthorizeUrl : AuthorizeUrl.Trim();

    public string ApiVersion => string.IsNullOrWhiteSpace(Version) ? DefaultVersion : Version.Trim();

    /// <summary>A <c>Notion-Version</c> value: a date.</summary>
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant)]
    internal static partial Regex VersionFormat();
}

/// <summary>
/// Startup checks for <see cref="NotionOptions"/>: the client ID and secret together or not at all, its URLs, and a version that is a date.
/// </summary>
public sealed class NotionOptionsValidator(IOptions<OutboundOptions> outbound) : IValidateOptions<NotionOptions>
{
    public ValidateOptionsResult Validate(string? name, NotionOptions options)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ClientId) != string.IsNullOrWhiteSpace(options.ClientSecret))
            errors.Add("Sources:Notion:ClientId and Sources:Notion:ClientSecret must be set together, or neither.");

        errors.AddRange(SecretAddress.Check(outbound.Value,
            ("Sources:Notion:ApiBaseUrl", options.ApiBaseUrl), ("Sources:Notion:AuthorizeUrl", options.AuthorizeUrl)));
        if (!string.IsNullOrWhiteSpace(options.Version) && !NotionOptions.VersionFormat().IsMatch(options.Version.Trim()))
            errors.Add("Sources:Notion:Version must be a Notion API version such as 2026-12-01.");

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
