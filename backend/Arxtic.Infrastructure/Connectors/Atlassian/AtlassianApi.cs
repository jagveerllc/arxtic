using System.Net;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.Credentials;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Atlassian;

/// <summary>A project's account on its site.</summary>
public sealed record AtlassianSession(AtlassianSite Site, ConnectorCredential Credential);

/// <summary>
/// Calls a product's REST API through the project's account. The site is checked (<see cref="SecretAddress"/>) when the
/// account connects and again here. After a 401 the account has to be connected again; a 429 postpones the check
/// (<see cref="SourceBusyException"/>). Errors never hold the site's own answer.
/// </summary>
public sealed class AtlassianApi(OutboundHttp http, IOptions<OutboundOptions> outbound, ICredentialAccess credentials)
{
    private static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = 128 };

    public async Task<AtlassianSession> SessionAsync(AtlassianProduct product, Guid projectId, CancellationToken ct)
    {
        var credential = await credentials.GetAsync(projectId, product.Type, ct);
        var reading = AtlassianSite.Read(product, credential.Settings, http, outbound.Value);
        return new AtlassianSession(
            reading.Site ?? throw new SourceReadException($"The {product.Name} account's site can't be used: {reading.Error} Reconnect {product.Name}."),
            credential);
    }

    /// <summary>The JSON object the API answers.</summary>
    /// <param name="path">What follows the API's root.</param>
    /// <param name="body">Posted as JSON; null asks with GET.</param>
    /// <param name="refusal">What a refusal means here, for people; null when its status says enough.</param>
    public async Task<JsonElement> SendAsync(
        AtlassianSession session, string path, object? body, int maxBytes, Func<HttpStatusCode, string?> refusal, CancellationToken ct)
    {
        var (site, credential) = session;
        var name = site.Product.Name;
        while (true)
        {
            var response = await http.SendAsync(new OutboundRequest(site.Api + path, body is null ? HttpMethod.Get : HttpMethod.Post)
            {
                Content = body is null ? null : new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
                Headers = [new("Authorization", site.Authorization(credential.AccessToken)), new("Accept", "application/json")],
                Timeout = SourceRequests.ProviderTimeout,
                MaxBytes = maxBytes
            }, ct);

            if (response.Status == HttpStatusCode.Unauthorized)
            {
                // There is no other token for a pasted one: this throws, and people see that the account needs them.
                credential = await credentials.RenewAsync(credential, ct);
                continue;
            }
            if (response.Status == HttpStatusCode.TooManyRequests)
                throw SourceBusyException.RateLimited(name, response.RetryAfter);
            if (!response.IsSuccess)
                throw new SourceReadException($"{name} answered {(int)response.Status}{(refusal(response.Status) is { } means ? $": {means}" : ".")}");
            try
            {
                using var document = JsonDocument.Parse(response.Body, ReadOptions);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                // Said below.
            }
            throw new SourceReadException($"{name} answered with something other than a search result. Check the site's address and kind (Cloud or Data Center).");
        }
    }
}
