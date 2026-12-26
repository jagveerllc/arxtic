using System.Net;
using Arxtic.Application.Connectors;
using Jagveer.Platform.Runtime.Outbound;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>What the connectors' requests and answers have in common.</summary>
internal static class SourceRequests
{
    /// <summary>The longest answer to read, unless the connector says otherwise.</summary>
    public const int MaxBytes = 1_500_000;

    /// <summary>Providers' own APIs are slower than a page.</summary>
    public static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Asks for the content only if it changed since <paramref name="previous"/>.</summary>
    public static IEnumerable<KeyValuePair<string, string>> IfChanged(ConnectorValidators? previous)
    {
        if (!string.IsNullOrEmpty(previous?.ETag))
            yield return new("If-None-Match", previous.ETag);
        if (!string.IsNullOrEmpty(previous?.LastModified))
            yield return new("If-Modified-Since", previous.LastModified);
    }

    extension(OutboundResponse response)
    {
        public bool IsNotModified => response.Status == HttpStatusCode.NotModified;

        public string? MediaType => response.ContentHeaders.ContentType?.MediaType;

        /// <summary>As sent, with its quotes.</summary>
        public string? ETag => response.Headers.ETag?.ToString();

        public string? LastModified => response.Header("Last-Modified");

        public string? Header(string name) =>
            response.Headers.TryGetValues(name, out var values) || response.ContentHeaders.TryGetValues(name, out values)
                ? values.FirstOrDefault()
                : null;

        /// <exception cref="SourceReadException">The answer is an error.</exception>
        public void EnsureSuccess()
        {
            if (!response.IsSuccess)
                throw SourceReadException.For(response.Status);
        }
    }
}
