using Arxtic.Application.Answers;
using Arxtic.Application.Assistant;
using Arxtic.Application.Connectors;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Options;

namespace Arxtic.Api.Startup;

/// <summary>
/// Arxtic's part of <c>GET /api/config</c> (<c>settings</c>): what this server has turned on. A workspace's plan can still
/// lack it. Anyone can read this.
/// </summary>
/// <param name="Assistant">AI is on and so is <c>Assistant:Enabled</c>.</param>
/// <param name="Answers">Ask your workspace (C49): the assistant is on and so is <c>Answers:Enabled</c>.</param>
/// <param name="Hooks">Sources may have hooks (C34).</param>
public sealed record WebSettings(
    AiSettings Ai, bool Assistant, bool Answers, bool Hooks, SourceConnectors Connectors)
{
    public static WebSettings Read(IServiceProvider services)
    {
        var models = services.GetRequiredService<AiModels>();
        var assistant = models.Enabled && services.GetRequiredService<IOptions<AssistantOptions>>().Value.Enabled;
        return new WebSettings(
            new AiSettings(models.Offered),
            assistant,
            assistant && services.GetRequiredService<IOptions<AnswersOptions>>().Value.Enabled,
            services.GetRequiredService<IOptions<SourceHooksOptions>>().Value.Enabled,
            new SourceConnectors(
                ConnectorCatalog.Available(services.GetRequiredService<IConnectorFactory>()),
                services.GetRequiredService<IOptions<GitHubOptions>>().Value.App.Configured));
    }
}

/// <summary>The models people may choose (C51), the default first. None: AI is off.</summary>
public sealed record AiSettings(IReadOnlyList<AiModel> Models);

/// <summary>The kinds of source this server has set up (C31.4), and whether projects can install its GitHub App.</summary>
public sealed record SourceConnectors(IReadOnlyList<ConnectorType> Available, bool GithubApp);
