using Arxtic.Application.Sources.Commands;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Application.Worker;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.InboundEmail;

public static class InboundEmailServiceCollectionExtensions
{
    /// <summary>
    /// Inbound email (CONTRACTS C40): <c>Sources:InboundEmail:*</c> (validated at startup), the InboundEmail connector
    /// (registered whether or not inbound email is on, so existing sources still resolve; its catalog entry says
    /// whether it's available), the route's receiver and parser, addresses for new sources, and the daily pruning.
    /// </summary>
    public static IServiceCollection AddInboundEmailConnector(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<InboundEmailOptions>()
            .Bind(configuration.GetSection(InboundEmailOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<InboundEmailOptions>, InboundEmailOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddMemoryCache();

        services.AddScoped<IInboundEmailStore, InboundEmailStore>();
        services.AddSingleton<IInboundMailParser, InboundMailParser>();
        services.AddSingleton<InboundHtmlGate>();
        services.AddSingleton<IInboundHtml, InboundHtml>();
        services.AddScoped<ISnsClient, SnsClient>();
        services.AddScoped<InboundAddresses>();
        services.AddScoped<InboundMessageBuilder>();
        services.AddScoped<InboundEmailReceiver>();
        // Every new InboundEmail source gets its address, whoever creates it.
        services.AddTransient<IPipelineBehavior<CreateSourceCommand, Source>, InboundAddressOnCreate>();

        services.AddSingleton<InboundMessagePruneClock>();
        services.AddScheduledSweep<InboundMessagePruneSweep>();

        return services.AddConnector<InboundEmailConnector>(ConnectorType.InboundEmail);
    }
}
