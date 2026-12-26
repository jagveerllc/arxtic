using Arxtic.Infrastructure.Archives;
using Arxtic.Infrastructure.Assistant;
using Arxtic.Infrastructure.Collaboration;
using Arxtic.Infrastructure.Documents;
using Arxtic.Infrastructure.LiveSections;
using Arxtic.Infrastructure.Pipeline;
using Arxtic.Infrastructure.Projects;
using Arxtic.Infrastructure.Retrieval;
using Arxtic.Infrastructure.Sources;
using Arxtic.Infrastructure.Users;
using Arxtic.Infrastructure.Workspaces;
using Jagveer.Platform.Runtime.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Infrastructure.Database;

public static class ArxticDatabase
{
    /// <summary>Every context, in the order of their migrations. They share one database, so no table is in two of them.</summary>
    public static IServiceCollection AddArxticDatabase(this IServiceCollection services, IConfiguration configuration) => services
        .Add<UsersDbContext>(configuration)
        .Add<WorkspacesDbContext>(configuration)
        .Add<ProjectsDbContext>(configuration)
        .Add<SourcesDbContext>(configuration)
        .Add<DocumentsDbContext>(configuration)
        .Add<LiveSectionsDbContext>(configuration)
        .Add<PipelineDbContext>(configuration)
        .Add<CollaborationDbContext>(configuration)
        .Add<AssistantDbContext>(configuration)
        .Add<RetrievalDbContext>(configuration)
        .Add<ArchivesDbContext>(configuration);

    private static IServiceCollection Add<TContext>(this IServiceCollection services, IConfiguration configuration) where TContext : DbContext =>
        services.AddDatabase<TContext>(configuration, postgres => postgres
            .MigrationsHistoryTable($"__EFMigrationsHistory_{typeof(TContext).Name}")
            .EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null));
}
