using Arxtic.Application.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Tools;

public static class ToolsServiceCollectionExtensions
{
    /// <summary>
    /// The tool layer (CONTRACTS C26) that MCP and the assistant share: every tool, scoped like the commands and queries
    /// it sends, and <see cref="IToolRegistry"/>. <c>Tools:*</c> is validated at startup. Needs documents, live sections,
    /// sources and collaboration registered too.
    /// </summary>
    public static IServiceCollection AddArxticTools(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ToolsOptions>().Bind(configuration.GetSection(ToolsOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ToolsOptions>, ToolsOptionsValidator>();
        services.AddScoped<ToolServices>();
        // Agents' and the assistant's edits (C26.3), which the assistant also uses directly.
        services.AddScoped<EditProposer>();

        // In C26.2's order: the order MCP lists them in.
        services.AddScoped<IArxticTool, ListProjectsTool>();
        services.AddScoped<IArxticTool, SearchTool>();
        services.AddScoped<IArxticTool, Arxtic.Application.Answers.FindPassagesTool>();
        services.AddScoped<IArxticTool, ListDocumentsTool>();
        services.AddScoped<IArxticTool, ReadDocumentTool>();
        services.AddScoped<IArxticTool, CreateDocumentTool>();
        services.AddScoped<IArxticTool, ProposeEditsTool>();
        services.AddScoped<IArxticTool, ApplyEditsTool>();
        services.AddScoped<IArxticTool, ListSuggestionsTool>();
        services.AddScoped<IArxticTool, AcceptSuggestionTool>();
        services.AddScoped<IArxticTool, RejectSuggestionTool>();
        services.AddScoped<IArxticTool, ListCommentsTool>();
        services.AddScoped<IArxticTool, CommentTool>();
        services.AddScoped<IArxticTool, ReplyTool>();
        services.AddScoped<IArxticTool, AddSourceTool>();
        services.AddScoped<IArxticTool, CreateLiveSectionTool>();
        services.AddScoped<IArxticTool, UpdateLiveSectionTool>();
        services.AddScoped<IArxticTool, RunSectionTool>();
        services.AddScoped<IArxticTool, SectionStatusTool>();
        services.AddScoped<IArxticTool, ListSourcesTool>();
        services.AddScoped<IArxticTool, CreateProjectTool>();
        services.AddScoped<IArxticTool, ListTemplatesTool>();
        services.AddScoped<IArxticTool, ListVersionsTool>();
        services.AddScoped<IArxticTool, ReadVersionTool>();
        services.AddScoped<IArxticTool, ReadSourceTool>();

        services.AddScoped<IToolRegistry, ToolRegistry>();
        return services;
    }
}
