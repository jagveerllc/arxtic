using Arxtic.Tests.TestSupport;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Api;

/// <summary>What opens without signing in, and with an API key. A new address belongs in neither list without a review.</summary>
public sealed class EndpointAccessTests
{
    [Fact]
    public async Task OnlyTheseOpenWithoutSigningIn()
    {
        await using var factory = new ArxticApiFactory();

        var open = Endpoints(factory)
            .Where(e => e.Metadata.GetMetadata<IAuthorizeData>() is null || e.Metadata.GetMetadata<IAllowAnonymous>() is not null);

        Assert.Equal(
            [
                "ANY /health/live",
                "ANY /health/ready",
                "GET /.well-known/oauth-protected-resource",
                "GET /.well-known/oauth-protected-resource/mcp",
                "GET /api/archives/{archiveId:guid}/download",
                "GET /api/config",
                "GET /api/connectors/github/setup",
                "GET /api/connectors/{provider}/callback",
                "GET /api/files/{fileId:guid}",
                "GET /api/manifest.webmanifest",
                "GET /api/public/{token}",
                "GET /api/public/{token}/files/{fileId:guid}",
                "POST /api/hooks/email",
                "POST /api/hooks/github",
                "POST /api/hooks/s/{hookId}",
                "POST /api/hooks/s/{hookId}/{token}",
                "POST /api/hooks/slack"
            ],
            open.Select(Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task OnlyTheseOpenWithAnApiKey()
    {
        await using var factory = new ArxticApiFactory();

        var open = Endpoints(factory).Where(e => e.Metadata.Any(m => m.GetType().Name == "AgentAccess"));

        Assert.Equal(
            [
                "GET /api/workspaces/{slug}/documents",
                "GET /api/workspaces/{slug}/documents/{documentId:guid}",
                "GET /api/workspaces/{slug}/documents/{documentId:guid}/comments",
                "GET /api/workspaces/{slug}/documents/{documentId:guid}/export",
                "GET /api/workspaces/{slug}/projects",
                "GET /api/workspaces/{slug}/projects/{projectId:guid}",
                "GET /api/workspaces/{slug}/search",
                "POST /api/workspaces/{slug}/comment-threads/{threadId:guid}/replies",
                "POST /api/workspaces/{slug}/documents",
                "POST /api/workspaces/{slug}/documents/{documentId:guid}/comments",
                "POST /api/workspaces/{slug}/projects",
                "POST /mcp"
            ],
            open.Select(Name).Order(StringComparer.Ordinal));
    }

    private static IEnumerable<RouteEndpoint> Endpoints(ArxticApiFactory factory)
    {
        factory.CreateClient();
        return factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
    }

    private static string Name(RouteEndpoint endpoint) =>
        $"{string.Join(',', endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["ANY"])} /{endpoint.RoutePattern.RawText!.Trim('/')}";
}
