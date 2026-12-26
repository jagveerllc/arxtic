using Arxtic.Application.Answers;
using Arxtic.Application.Assistant;
using Arxtic.Domain.Assistant;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Assistant;

public static class AssistantServiceCollectionExtensions
{
    /// <summary>
    /// The assistant (CONTRACTS C28; <c>Assistant:*</c>, validated at startup): its runs, the runner and, in a process
    /// that serves the API (<paramref name="servesApi"/>), the queue that runs requests and cleans up stale ones; and Ask
    /// your workspace (C49; <c>Answers:*</c>), which runs as its requests. The DbContext is registered with the others in
    /// <c>AddArxticDatabase</c>. Needs AI, retrieval, documents, search, live sections, usage and the tool layer
    /// registered too.
    /// </summary>
    public static IServiceCollection AddAssistant(this IServiceCollection services, IConfiguration configuration, bool servesApi)
    {
        services.AddOptions<AssistantOptions>().Bind(configuration.GetSection(AssistantOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<AssistantOptions>, AssistantOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);

        services.AddScoped<IAssistantRunRepository, AssistantRunRepository>();
        services.AddScoped<AssistantAdmission>();
        services.AddScoped<AssistantRunner>();

        services.AddOptions<AnswersOptions>().Bind(configuration.GetSection(AnswersOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<AnswersOptions>, AnswersOptionsValidator>();
        services.AddScoped<IAnswerCorpus, WorkspaceAnswerCorpus>();
        services.AddScoped<WorkspaceRetriever>();
        services.AddScoped<WorkspaceAnswerer>();
        services.AddSingleton<AssistantQueue>();
        if (servesApi)
            services.AddHostedService(provider => provider.GetRequiredService<AssistantQueue>());
        return services;
    }
}
