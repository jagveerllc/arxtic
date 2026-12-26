using Arxtic.Application.Collaboration.Comments;
using Arxtic.Application.Collaboration.Mentions;
using Arxtic.Application.Documents;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.Worker;
using Arxtic.Domain.Collaboration;
using Arxtic.Infrastructure.Users;
using Jagveer.Platform.Runtime.Push;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Arxtic.Infrastructure.Collaboration;

public static class CollaborationServiceCollectionExtensions
{
    /// <summary>
    /// Collaboration: comments and mentions, notifications from them and from people's suggestions, the sweeps that
    /// find mentions in documents and follow people's suggestions, all with document access through
    /// <see cref="IDocumentAccessResolver"/> (registered with documents). The DbContext is registered with the others in <c>AddArxticDatabase</c>. Needs
    /// documents, live sections and workspaces registered too.
    /// </summary>
    public static IServiceCollection AddCollaboration(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);

        services.AddScoped<ICommentRepository, CommentRepository>();
        services.AddScoped<IDocumentMentionRepository, DocumentMentionRepository>();
        services.AddScoped<IDocumentAudience, DocumentAudience>();
        services.AddScoped<CommentViewBuilder>();
        services.AddScoped<CommentNotifier>();
        services.AddScoped<NotificationSender>();
        services.AddScoped<VisibleNotifications>();
        services.AddScoped<NotificationViews>();
        services.AddPush<UsersDbContext>().AddScoped<INotificationPush, NotificationPush>();
        services.AddScoped<PersonSuggestions>();

        services.AddScheduledSweep<DocumentMentionSweep>();
        services.AddScheduledSweep<PersonSuggestionSweep>();
        return services;
    }
}
