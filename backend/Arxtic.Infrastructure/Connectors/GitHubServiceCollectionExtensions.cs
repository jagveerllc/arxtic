using Arxtic.Application.GitHub;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Arxtic.Infrastructure.Connectors.Platform;

namespace Arxtic.Infrastructure.Connectors;

public static class GitHubServiceCollectionExtensions
{
    /// <summary>
    /// GitHub (CONTRACTS C35): the <c>GitHub:*</c> settings, validated at startup and the App's installation tokens.
    /// Needs the outbound guard (<c>AddSources</c>).
    /// </summary>
    public static IServiceCollection AddGitHub(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<GitHubOptions>()
            .Bind(configuration.GetSection(GitHubOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<GitHubOptions>, GitHubOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IGitHubAppTokens, GitHubAppTokens>();
        services.AddScoped<IGitHubInstallations, GitHubInstallations>();
        return services;
    }
}
