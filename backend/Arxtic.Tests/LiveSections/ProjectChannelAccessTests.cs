using System.Net;
using System.Net.Http.Json;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>Only people who may edit a project decide where its events are posted (CONTRACTS C47).</summary>
public sealed class ProjectChannelAccessTests
{
    [Fact]
    public async Task ViewersAreRefused_AndAnotherWorkspacesProjectIsNotFound()
    {
        var projects = new InMemoryProjectRepository();
        await using var factory = new ArxticApiFactory(configureServices: services =>
        {
            services.AddSingleton<IProjectRepository>(projects);
            services.AddInMemoryLiveSections();
        });
        var (owner, viewer, outsider) = (new User("user|max", "Max", "max@example.com"), new User("user|vera", "Vera", "vera@example.com"),
            new User("user|otto", "Otto", "otto@example.com"));
        factory.Users.Users.AddRange([owner, viewer, outsider]);
        var acme = factory.Workspaces.AddTeam("Acme", owner.Id);
        factory.Workspaces.AddMember(acme, viewer, WorkspaceRole.Viewer);
        var other = factory.Workspaces.AddTeam("Other", outsider.Id);
        var roadmap = new Project("Roadmap", acme.Id, owner.Id);
        projects.Projects.Add(roadmap);

        foreach (var (user, slug, status) in new[]
                 {
                     (viewer, acme.Slug, HttpStatusCode.Forbidden), (outsider, acme.Slug, HttpStatusCode.NotFound),
                     (outsider, other.Slug, HttpStatusCode.NotFound)
                 })
        {
            var client = OidcTestTokens.Client(factory, OidcTestTokens.Token(user.Sub, name: user.Name));
            var path = $"/api/workspaces/{slug}/projects/{roadmap.Id}/channel";
            (await client.GetAsync(path)).StatusCode.Should().Be(status);
            (await client.PutAsJsonAsync(path, new { format = "slack", address = "https://hooks.slack.com/services/x", events = new[] { "stale" } }))
                .StatusCode.Should().Be(status);
            (await client.PostAsync($"{path}/test", null)).StatusCode.Should().Be(status);
            (await client.DeleteAsync(path)).StatusCode.Should().Be(status);
        }
    }
}
