using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Google;

/// <summary>
/// <c>Sources:Google</c> (CONTRACTS C36): the OAuth client, the provider's URLs and the read caps. Without a client
/// ID and secret the connector is listed as not set up, and nothing else needs setting. An empty value counts as unset,
/// so compose's empty pass-throughs keep the defaults.
/// </summary>
public sealed class GoogleOptions
{
    public const string SectionName = "Sources:Google";

    public const string DefaultApiBaseUrl = "https://www.googleapis.com";
    public const string DefaultSheetsApiBaseUrl = "https://sheets.googleapis.com";
    public const string DefaultOAuthBaseUrl = "https://oauth2.googleapis.com";
    public const string DefaultAuthorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth";

    public const int DefaultMaxSheetRows = 2000;
    public const int DefaultMaxSheetColumns = 50;

    public string? ClientId { get; set; }

    /// <summary>A secret.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Drive (server-side).</summary>
    public string? ApiBaseUrl { get; set; }

    /// <summary>The Sheets API (server-side): Google serves it on its own host, not under <see cref="ApiBaseUrl"/>.</summary>
    public string? SheetsApiBaseUrl { get; set; }

    /// <summary>The token and revocation endpoints (server-side).</summary>
    public string? OAuthBaseUrl { get; set; }

    /// <summary>Where the browser signs in (browser-facing).</summary>
    public string? AuthorizeUrl { get; set; }

    public int? MaxSheetRows { get; set; }

    public int? MaxSheetColumns { get; set; }

    /// <summary>Both the client ID and secret are set.</summary>
    public bool Configured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public string Api => Url(ApiBaseUrl, DefaultApiBaseUrl);

    public string SheetsApi => Url(SheetsApiBaseUrl, DefaultSheetsApiBaseUrl);

    public string OAuth => Url(OAuthBaseUrl, DefaultOAuthBaseUrl);

    public string Authorize => string.IsNullOrWhiteSpace(AuthorizeUrl) ? DefaultAuthorizeUrl : AuthorizeUrl.Trim();

    public int SheetRows => MaxSheetRows ?? DefaultMaxSheetRows;

    public int SheetColumns => MaxSheetColumns ?? DefaultMaxSheetColumns;

    /// <summary>A base URL without its trailing slash, or the default when unset.</summary>
    private static string Url(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim().TrimEnd('/');
}

/// <summary>
/// Startup checks for <see cref="GoogleOptions"/>: the client ID and secret together or not at all, its URLs, and the caps' ranges.
/// </summary>
public sealed class GoogleOptionsValidator(IOptions<OutboundOptions> outbound) : IValidateOptions<GoogleOptions>
{
    public const int LargestSheetRows = 20_000;
    public const int LargestSheetColumns = 200;

    public ValidateOptionsResult Validate(string? name, GoogleOptions options)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ClientId) != string.IsNullOrWhiteSpace(options.ClientSecret))
            errors.Add("Sources:Google:ClientId and Sources:Google:ClientSecret must be set together, or neither.");

        errors.AddRange(SecretAddress.Check(outbound.Value,
            ("Sources:Google:ApiBaseUrl", options.ApiBaseUrl),
            ("Sources:Google:SheetsApiBaseUrl", options.SheetsApiBaseUrl), ("Sources:Google:OAuthBaseUrl", options.OAuthBaseUrl),
            ("Sources:Google:AuthorizeUrl", options.AuthorizeUrl)));

        if (options.SheetRows is < 1 or > LargestSheetRows)
            errors.Add($"Sources:Google:MaxSheetRows must be between 1 and {LargestSheetRows}.");
        if (options.SheetColumns is < 1 or > LargestSheetColumns)
            errors.Add($"Sources:Google:MaxSheetColumns must be between 1 and {LargestSheetColumns}.");

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
