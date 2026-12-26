using System.Net;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using FluentValidation;
using FluentValidation.Results;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Atlassian;

/// <summary>
/// Checks a pasted token of an Atlassian product (CONTRACTS C39.1, C33.3) with one call that says who is asking
/// (<see cref="AtlassianProduct.WhoAmI"/>). The site is checked first, before anything is sent: an absolute https URL
/// (http only for a host in <c>Outbound:AllowedHosts</c>), and an address the outbound guard lets through, so a private
/// address is refused unless it's allowlisted.
/// <list type="bullet">
/// <item>A problem with the metadata (the site, its kind, the email address), a site that can't be reached or that
/// redirects elsewhere, or a site without the product: 400, naming the metadata key.</item>
/// <item>The product refusing the token: 422 <c>credential-rejected</c>.</item>
/// </list>
/// The account is the site's origin, labelled <c>Jira (&lt;host&gt;)</c>; the metadata keeps the site, the kind and,
/// for Cloud, the email address, which signs every request. Nothing thrown holds the token or the site's own answer.
/// </summary>
public sealed class AtlassianTokenCredentialChecker(AtlassianProduct product, OutboundHttp http, IOptions<OutboundOptions> outbound) : ITokenCredentialChecker
{
    /// <summary>The most the answer may hold.</summary>
    public const int MaxAccountBytes = 256 * 1024;

    public ConnectorType Provider => product.Type;

    public async Task<OutsideProfile> CheckAsync(string token, JsonElement metadata, CancellationToken ct)
    {
        var reading = AtlassianSite.Read(product, metadata, http, outbound.Value);
        var site = reading.Site ?? throw Invalid(reading.Key!, reading.Error!);
        var url = site.Api + product.WhoAmI;

        OutboundResponse response;
        try
        {
            response = await http.SendAsync(new OutboundRequest(url)
            {
                Headers = [new("Authorization", site.Authorization(token)), new("Accept", "application/json")],
                Timeout = SourceRequests.ProviderTimeout,
                MaxBytes = MaxAccountBytes
            }, ct);
        }
        catch (OutboundException ex)
        {
            throw Invalid("site", ex.MayWorkLater
                ? $"Arxtic couldn't reach {product.Name} at that site."
                : $"That {product.Name} site is on an address Arxtic may not reach, such as a private network. An operator can allow its host in Outbound:AllowedHosts.");
        }

        // A redirect drops the token (it's sent to the site only), so say where the site went instead.
        if (!SameAddress(response.Url, url))
            throw Invalid("site", $"That site sends requests elsewhere ({response.Url.Host}). Give the address it redirects to.");
        switch (response.Status)
        {
            case HttpStatusCode.Unauthorized:
                throw new CredentialRejectedException(Provider, site.Flavor == AtlassianFlavor.Cloud
                    ? $"{product.Name} didn't accept the token with that email address"
                    : $"{product.Name} didn't accept the token");
            case HttpStatusCode.Forbidden:
                throw new CredentialRejectedException(Provider, $"{product.Name} refused the account (403)");
            case HttpStatusCode.NotFound:
                throw Invalid("site", $"There's no {product.Name} REST API at that site (404). Check the address and the kind of site ({site.FlavorName}).");
            case HttpStatusCode.TooManyRequests:
                throw new SourceReadException($"{product.Name} is rate-limiting requests. Try again in a minute.");
            case var status when !response.IsSuccess:
                throw new SourceReadException($"{product.Name} answered {(int)status}. Try again later.");
        }

        try
        {
            using var document = JsonDocument.Parse(response.Body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            // Confluence answers a token it doesn't know as nobody, where the site lets anyone read.
            if (document.RootElement.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "anonymous")
                throw new CredentialRejectedException(Provider, $"{product.Name} didn't accept the token");
        }
        catch (JsonException)
        {
            throw Invalid("site", $"That site answered, but not as {product.Name} does. Check the address and the kind of site.");
        }

        return new OutsideProfile(site.Origin, $"{product.Name} ({site.Host})", site.ToMetadata());
    }

    private static bool SameAddress(Uri reached, string requested) =>
        Uri.TryCreate(requested, UriKind.Absolute, out var asked) && Uri.Compare(reached, asked,
            UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static ValidationException Invalid(string key, string message) =>
        new([new ValidationFailure($"metadata.{key}", message)]);
}
