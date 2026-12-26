using System.Text;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Collab;

/// <summary>
/// The <c>Collab</c> configuration section: how the API and the worker reach the collab service, which keeps
/// document content (CONTRACTS C6, C7). Unset, the backend still starts, but documents can't be created or opened
/// for editing (502 <c>collab-unavailable</c>).
/// </summary>
public sealed class CollabOptions
{
    public const string SectionName = "Collab";

    /// <summary>Shortest secret accepted, in UTF-8 bytes (HS256 wants a key at least as long as its hash).</summary>
    public const int MinSecretBytes = 32;

    /// <summary>The collab service's internal base URL, for example <c>http://collab:8081</c>. Never a public URL.</summary>
    public string? Url { get; set; }

    /// <summary>Secret. The bearer token on every request to the collab service's <c>/internal</c> API.</summary>
    public string? InternalSecret { get; set; }

    /// <summary>Secret. Signs the short-lived collab tokens browsers connect with (HS256 over its UTF-8 bytes).</summary>
    public string? TokenSecret { get; set; }

    /// <summary>The internal API can be called.</summary>
    public bool ServiceConfigured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(InternalSecret);
}

/// <summary>
/// Fails startup when the collab settings are set but unusable: a URL that isn't absolute http(s), a URL without
/// both secrets, a secret shorter than <see cref="CollabOptions.MinSecretBytes"/>, or the same value for both
/// secrets (a leaked token secret must not open the internal API). Leaving everything unset is valid.
/// </summary>
public sealed class CollabOptionsValidator : IValidateOptions<CollabOptions>
{
    public ValidateOptionsResult Validate(string? name, CollabOptions options)
    {
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(options.Url))
        {
            if (!Uri.TryCreate(options.Url, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
                errors.Add($"Collab:Url must be an absolute http or https URL, not '{options.Url}'.");
            if (string.IsNullOrWhiteSpace(options.InternalSecret) || string.IsNullOrWhiteSpace(options.TokenSecret))
                errors.Add("Collab:Url requires Collab:InternalSecret and Collab:TokenSecret.");
        }

        CheckLength(options.InternalSecret, "Collab:InternalSecret", errors);
        CheckLength(options.TokenSecret, "Collab:TokenSecret", errors);

        if (!string.IsNullOrWhiteSpace(options.InternalSecret) && options.InternalSecret == options.TokenSecret)
            errors.Add("Collab:InternalSecret and Collab:TokenSecret must be different values.");

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void CheckLength(string? secret, string key, List<string> errors)
    {
        if (!string.IsNullOrWhiteSpace(secret) && Encoding.UTF8.GetByteCount(secret) < CollabOptions.MinSecretBytes)
            errors.Add($"{key} must be at least {CollabOptions.MinSecretBytes} bytes long.");
    }
}
