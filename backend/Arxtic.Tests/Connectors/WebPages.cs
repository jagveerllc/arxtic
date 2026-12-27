using Arxtic.Application.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.Fakes;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Arxtic.Tests.Connectors;

internal static class WebPages
{
    public static WebPageConnector Connector(OutboundHttp http, SourcesOptions? options = null)
    {
        var settings = Options.Create(options ?? new SourcesOptions());
        return new WebPageConnector(http, TestCredentials.App(), settings, new WebPageExtractionGate(settings), NullLogger<WebPageConnector>.Instance);
    }
}
