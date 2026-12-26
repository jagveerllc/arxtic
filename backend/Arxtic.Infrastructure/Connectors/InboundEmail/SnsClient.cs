using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Connectors.InboundEmail;

/// <summary>
/// <see cref="ISnsClient"/> through the outbound guard (<see cref="OutboundHttp"/>, CONTRACTS C31.3). Only
/// <see cref="SnsHosts"/> URLs are fetched, and a fetch whose redirects end anywhere else is refused. A signing
/// certificate is cached for a day by its URL (as PEM, so each caller gets its own certificate object).
/// </summary>
public sealed class SnsClient(OutboundHttp http, IMemoryCache cache, ILogger<SnsClient> logger) : ISnsClient
{
    public static readonly TimeSpan CertificateLifetime = TimeSpan.FromDays(1);
    private const int MaxCertificateBytes = 64 * 1024;
    private const int MaxConfirmationBytes = 64 * 1024;

    public async Task<X509Certificate2?> GetCertificateAsync(Uri url, CancellationToken ct)
    {
        if (!SnsHosts.IsAllowed(url))
            return null;
        var key = $"sns-certificate:{url.AbsoluteUri}";
        if (!cache.TryGetValue(key, out string? pem))
        {
            pem = await FetchAsync(url, MaxCertificateBytes, ct);
            if (pem is null)
                return null;
            cache.Set(key, pem, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = CertificateLifetime });
        }
        try
        {
            if (!IsCertificatesOnly(pem ?? string.Empty))
                throw new CryptographicException("Not only PEM certificates.");
            return X509Certificate2.CreateFromPem(pem);
        }
        catch (CryptographicException)
        {
            logger.LogWarning("The SNS signing certificate at {Host} isn't PEM certificates only", url.Host);
            cache.Remove(key);
            return null;
        }
    }

    /// <summary>
    /// The body holds PEM certificates and nothing else (whitespace around them): no text before or between them and no
    /// other kind of block, so a page that merely contains a certificate isn't taken. The first is the one used.
    /// </summary>
    internal static bool IsCertificatesOnly(string body)
    {
        var rest = body.AsSpan().Trim();
        if (rest.IsEmpty)
            return false;
        while (!rest.IsEmpty)
        {
            if (!PemEncoding.TryFind(rest, out var fields) || fields.Location.Start.Value != 0
                || !rest[fields.Label].SequenceEqual("CERTIFICATE"))
                return false;
            rest = rest[fields.Location.End.Value..].TrimStart();
        }
        return true;
    }

    public async Task<bool> ConfirmSubscriptionAsync(Uri subscribeUrl, CancellationToken ct)
    {
        if (!SnsHosts.IsAllowed(subscribeUrl))
            return false;
        var confirmed = await FetchAsync(subscribeUrl, MaxConfirmationBytes, ct) is not null;
        // The URL carries the subscription's token in its query: log only the host.
        logger.LogInformation(confirmed ? "SNS subscription confirmed at {Host}" : "SNS subscription not confirmed at {Host}", subscribeUrl.Host);
        return confirmed;
    }

    /// <summary>The body of a 2xx answer that ended on an SNS URL, or null.</summary>
    private async Task<string?> FetchAsync(Uri url, int maxBytes, CancellationToken ct)
    {
        try
        {
            var response = await http.SendAsync(new OutboundRequest(url.AbsoluteUri)
            {
                MaxBytes = maxBytes,
                Timeout = SourceRequests.ProviderTimeout
            }, ct);
            if (!SnsHosts.IsAllowed(response.Url))
            {
                logger.LogWarning("An SNS fetch from {Host} was redirected off SNS; refused", url.Host);
                return null;
            }
            if (!response.IsSuccess)
            {
                logger.LogWarning("SNS at {Host} answered {Status}", url.Host, (int)response.Status);
                return null;
            }
            return response.Text;
        }
        catch (OutboundException ex)
        {
            logger.LogWarning("Fetching from SNS at {Host} failed: {Error}", url.Host, ex.Message);
            return null;
        }
    }
}
