using Arxtic.Application.Authorization;
using Arxtic.Application.Worker;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Users;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Infrastructure.Workspaces;

public static class WorkspacesServiceCollectionExtensions
{
    /// <summary>The app's copy of people and workspaces, how it follows Accounts, and the activity log.</summary>
    public static IServiceCollection AddWorkspaces(this IServiceCollection services)
    {
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IWorkspaceRepository, WorkspaceRepository>();
        services.AddScoped<IAccessControlService, AccessControlService>();
        services.AddScoped<ISignInStore, SignInStore>();
        services.AddScoped<WorkspaceContentEraser>();
        services.AddScoped<IAccountEraser, AccountEraser>();
        services.AddScoped<ITeamEraser, TeamEraser>();

        // The activity log (C50): recorded by the handlers that change access, pruned by the worker.
        services.AddScoped<IWorkspaceActivityRepository, WorkspaceActivityRepository>();
        services.AddScoped<IWorkspaceActivityLog, WorkspaceActivityLog>();
        services.AddSingleton<WorkspaceActivityPruneClock>();
        services.AddScheduledSweep<WorkspaceActivityPruneSweep>();
        return services;
    }
}
