using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arxtic.Tests.TestSupport;

/// <summary>The real <see cref="OutboundHttp"/>, with a test's handler in place of the network.</summary>
public static class TestOutbound
{
    /// <summary>Any request fails the test.</summary>
    public static OutboundHttp None => On(() => throw new InvalidOperationException("No requests here."));

    public static OutboundHttp On(HttpMessageHandler handler, params string[] allowedHosts) => On(() => handler, allowedHosts);

    public static OutboundHttp On(Func<HttpMessageHandler> handler, params string[] allowedHosts) =>
        new(new Clients(handler), Allow(allowedHosts));

    /// <summary>The setting <c>Outbound:AllowedHosts</c>.</summary>
    public static IOptions<OutboundOptions> Allow(params string[] hosts) => Options.Create(new OutboundOptions { AllowedHosts = [.. hosts] });

    /// <summary>The same for a whole app.</summary>
    public static IServiceCollection AnswerOutbound(this IServiceCollection services, Func<HttpMessageHandler> handler)
    {
        services.AddHttpClient(OutboundHttp.ClientName).ConfigurePrimaryHttpMessageHandler(handler);
        return services;
    }

    private sealed class Clients(Func<HttpMessageHandler> handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler(), disposeHandler: false);
    }
}
