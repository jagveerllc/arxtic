using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.GitHub;
using Arxtic.Application.Retrieval;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Usage;
using Arxtic.Application.Workspaces;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Options;

namespace Arxtic.Api.Startup;

/// <summary>
/// Work done after the host is built and before it starts serving.
/// </summary>
public static class StartupTasks
{
    /// <summary>
    /// One line for a startup that failed: the exception's message and its inner ones down to the base exception,
    /// outermost first, so the cause ("Connection refused") shows behind wrappers such as EF Core's "transient failure"
    /// retry message. A database failure that doesn't name the server ends with the host and port from the connection
    /// string (never its password).
    /// </summary>
    public static string DescribeFailure(Exception exception, IConfiguration? configuration = null)
    {
        var messages = new List<string>();
        var database = false;
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            database |= ex is Npgsql.NpgsqlException;
            var message = string.Join(' ', ex.Message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
            if (message.Length > 0 && !messages.Contains(message))
                messages.Add(message);
        }
        var line = messages.Count == 0 ? exception.GetType().Name : string.Join(": ", messages);
        if (database && configuration is not null && DatabaseServer(configuration) is { } server
            && !line.Contains(server.Host, StringComparison.OrdinalIgnoreCase))
            line += $" (database {server.Host}:{server.Port})";
        return line + ".";
    }

    /// <summary>The host and port of the database, or null when they can't be read.</summary>
    private static (string Host, int Port)? DatabaseServer(IConfiguration configuration)
    {
        try
        {
            var given = new Npgsql.NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Database"));
            if (given.Host is { Length: > 0 } host) return (host, given.Port);
            return configuration["Database:Host"] is { Length: > 0 } part ? (part, configuration.GetValue("Database:Port", 5432)) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Optional integrations never stop startup. Each reports whether it is on; disabled ones log a warning and
    /// show as disabled in <c>GET /api/config</c>.
    /// </summary>
    public static void LogOptionalIntegrations(this WebApplication app)
    {
        var ai = app.Services.GetRequiredService<IOptions<AiOptions>>().Value;
        var gitHub = app.Services.GetRequiredService<IOptions<GitHubOptions>>().Value;

        if (ai.Enabled)
            app.Logger.LogInformation("AI: {AiProvider} with model {AiModel}", ai.Provider.ToString().ToLowerInvariant(),
                app.Services.GetRequiredService<AiModels>().Default.Id);
        else
            app.Logger.LogWarning("AI is disabled (Ai:Provider is 'none'); AI features are unavailable");

        var retrieval = app.Services.GetRequiredService<IOptions<RetrievalOptions>>().Value;
        if (retrieval.IsActive(ai))
            app.Logger.LogInformation("Retrieval: {Provider} embeddings with model {Model} ({Dimensions} dimensions)",
                retrieval.ProviderFor(ai).ToString()!.ToLowerInvariant(), retrieval.Model, retrieval.Dimensions);

        if (!app.Services.GetRequiredService<IOptions<CollabOptions>>().Value.ServiceConfigured)
            app.Logger.LogWarning(
                "The collab service is not configured (Collab:Url, Collab:InternalSecret, Collab:TokenSecret); " +
                "documents can't be created or edited");

        if (gitHub.App.Configured)
            app.Logger.LogInformation("GitHub App: {Slug}, at {GitHubApi}; its webhook is {HookUrl}", gitHub.App.Slug, gitHub.ApiBaseUrl,
                app.Services.GetRequiredService<IOptions<AppOptions>>().Value.BuildUrl("/api/hooks/github"));
        else
            app.Logger.LogInformation(
                "The GitHub App is not set up (GitHub:App); GitHub sources can still read public repositories, or use a token");

        // Source hooks (CONTRACTS C34): off by default.
        if (app.Services.GetRequiredService<IOptions<Arxtic.Application.Sources.Hooks.SourceHooksOptions>>().Value.Enabled)
            app.Logger.LogInformation("Source hooks are on: senders post to {HookUrl}",
                app.Services.GetRequiredService<IOptions<AppOptions>>().Value.BuildUrl(Arxtic.Api.Endpoints.HookEndpoints.HookPathPrefix + "…"));
    }
}
