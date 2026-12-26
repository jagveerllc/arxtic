namespace Arxtic.Application.Common;

/// <summary>
/// Process role. The same image runs the HTTP API, the background worker, or both.
/// </summary>
public enum AppRole
{
    /// <summary>Serves HTTP only. Runs database migrations on startup.</summary>
    Api,

    /// <summary>Serves health endpoints and runs the job processor and schedule sweep.</summary>
    Worker,

    /// <summary>Both of the above in one process (local development, small installs).</summary>
    All
}

/// <summary>
/// Settings from the <c>App</c> configuration section.
/// </summary>
public sealed class AppOptions
{
    public const string SectionName = "App";

    /// <summary>
    /// The URL users reach the app on, for example <c>https://arxtic.example.com</c>.
    /// Used to build redirect URLs (connectors' sign-in callbacks) and hook URLs. Checked by <c>AddAccounts</c>.
    /// </summary>
    public string PublicUrl { get; set; } = "http://localhost:8080";

    public AppRole Role { get; set; } = AppRole.Api;

    public bool ServesApi => Role is AppRole.Api or AppRole.All;

    public bool RunsWorker => Role is AppRole.Worker or AppRole.All;

    /// <summary>
    /// Builds an absolute URL on <see cref="PublicUrl"/>. <paramref name="relativePath"/> may include a query string.
    /// </summary>
    public string BuildUrl(string relativePath) =>
        $"{PublicUrl.TrimEnd('/')}/{relativePath.TrimStart('/')}";
}
