using System.Diagnostics;
using System.Reflection;
using Arxtic.Application.Common;
using Arxtic.Application.Worker;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Arxtic.Api.Telemetry;

public static class TelemetryServiceCollectionExtensions
{
    /// <summary>The database driver's own spans and metrics.</summary>
    private const string Npgsql = "Npgsql";
    private const string Ai = "Jagveer.Platform.Ai";

    /// <summary>
    /// Traces and metrics over OTLP when <c>Telemetry:OtlpEndpoint</c> is set: incoming requests (by route, never
    /// the raw path), outgoing HTTP calls, database commands, the runtime, and Arxtic's own jobs, model calls and
    /// source checks (<see cref="ArxticTelemetry"/>). Nothing is collected or exported otherwise.
    /// </summary>
    public static IServiceCollection AddArxticTelemetry(this IServiceCollection services, IConfiguration configuration, AppOptions app)
    {
        var section = configuration.GetSection(TelemetryOptions.SectionName);
        services.AddOptions<TelemetryOptions>().Bind(section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<TelemetryOptions>, TelemetryOptionsValidator>();

        var options = section.Get<TelemetryOptions>() ?? new TelemetryOptions();
        if (!options.Enabled)
            return services;

        // An invalid endpoint fails startup through the validator, with the other settings' errors.
        if (new TelemetryOptionsValidator().Validate(null, options).Failed)
            return services;

        var protocol = options.OtlpProtocol == TelemetryProtocol.HttpProtobuf ? OtlpExportProtocol.HttpProtobuf : OtlpExportProtocol.Grpc;
        var version = typeof(TelemetryServiceCollectionExtensions).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                string.IsNullOrWhiteSpace(options.ServiceName) ? DefaultServiceName(app.Role) : options.ServiceName.Trim(),
                serviceVersion: version.Split('+')[0],
                serviceInstanceId: Environment.MachineName))
            .WithTracing(tracing => tracing
                .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(options.TraceSampleRatio)))
                .AddSource(ArxticTelemetry.Name, Ai, Npgsql)
                .AddAspNetCoreInstrumentation(aspNetCore =>
                {
                    aspNetCore.Filter = context => !context.Request.Path.StartsWithSegments("/health");
                    aspNetCore.EnrichWithHttpResponse = KeepRouteOnly;
                })
                .AddHttpClientInstrumentation()
                .AddOtlpExporter(exporter =>
                {
                    exporter.Protocol = protocol;
                    exporter.Endpoint = options.EndpointFor("traces");
                }))
            .WithMetrics(metrics => metrics
                .AddMeter(ArxticTelemetry.Name, Ai, Npgsql)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddOtlpExporter(exporter =>
                {
                    exporter.Protocol = protocol;
                    exporter.Endpoint = options.EndpointFor("metrics");
                }));

        // The job queue's gauges, counted by the worker every 30 seconds.
        if (app.RunsWorker)
        {
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton(ArxticTelemetry.JobQueue);
            services.AddHostedService<JobQueueGaugeService>();
        }

        return services;
    }

    public static string DefaultServiceName(AppRole role) => role switch
    {
        AppRole.Api => "arxtic-api",
        AppRole.Worker => "arxtic-worker",
        _ => "arxtic",
    };

    /// <summary>
    /// Replaces a request span's path with its route's template, and drops the query: paths and queries can carry
    /// secrets (a share link's token, a hook's secret) that have no place in telemetry.
    /// </summary>
    public static void KeepRouteOnly(Activity activity, HttpResponse response)
    {
        var route = (response.HttpContext.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        activity.SetTag("url.path", route is null ? null : "/" + route.TrimStart('/'));
        activity.SetTag("url.query", null);
    }
}
