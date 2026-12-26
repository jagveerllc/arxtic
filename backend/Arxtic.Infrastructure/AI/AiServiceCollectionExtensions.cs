using Arxtic.Application.Ai.Sections;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Infrastructure.AI;

public static class AiServiceCollectionExtensions
{
    /// <summary>The model of <c>Ai:*</c> (<see cref="IAiClient"/>), and what live sections ask it with.</summary>
    public static IServiceCollection AddArxticAi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddAi(configuration);
        // PatchValidatorOptions keeps its defaults unless the live sections backend configures it.
        services.AddOptions<PatchValidatorOptions>();
        services.AddSingleton<ISectionPromptBuilder, SectionPromptBuilder>();
        services.AddSingleton<IPatchValidator, PatchValidator>();
        services.AddSingleton<SourceSummaryCache>();
        services.AddTransient<ISourceDigest, SourceDigest>();
        return services;
    }
}
