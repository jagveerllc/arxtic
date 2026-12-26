using System.Diagnostics;
using Arxtic.Api.Telemetry;
using Arxtic.Application.Common;
using Arxtic.Application.Worker;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Xunit;

namespace Arxtic.Tests.Api;

/// <summary>Telemetry:* turns OTLP traces and metrics on, and a request span keeps its route, never its path.</summary>
public class TelemetryTests
{
    [Fact]
    public void WithoutAnEndpoint_NothingIsCollected()
    {
        using var services = Build(new());

        services.GetService<TracerProvider>().Should().BeNull();
        services.GetService<MeterProvider>().Should().BeNull();
        services.GetRequiredService<IOptions<TelemetryOptions>>().Value.Enabled.Should().BeFalse();
    }

    [Theory]
    [InlineData("Grpc")]
    [InlineData("HttpProtobuf")]
    public void WithAnEndpoint_TracesAndMetricsAreExported(string protocol)
    {
        using var services = Build(new() { ["Telemetry:OtlpEndpoint"] = "http://otel-collector:4317", ["Telemetry:OtlpProtocol"] = protocol });

        services.GetService<TracerProvider>().Should().NotBeNull();
        services.GetService<MeterProvider>().Should().NotBeNull();
    }

    [Theory]
    [InlineData(AppRole.Worker, true)]
    [InlineData(AppRole.All, true)]
    [InlineData(AppRole.Api, false)]
    public void TheWorker_CountsTheJobQueue_OnlyWithAnEndpoint(AppRole role, bool counts)
    {
        var off = new ServiceCollection().AddLogging();
        off.AddArxticTelemetry(new ConfigurationBuilder().Build(), new AppOptions { Role = role });
        off.Should().NotContain(d => d.ImplementationType == typeof(JobQueueGaugeService));

        var on = new ServiceCollection().AddLogging();
        on.AddArxticTelemetry(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Telemetry:OtlpEndpoint"] = "http://collector:4317" }).Build(),
            new AppOptions { Role = role });
        on.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(JobQueueGaugeService)).Should().Be(counts);
    }

    [Theory]
    [InlineData("Grpc", "http://collector:4317", "traces", "http://collector:4317/")]
    [InlineData("HttpProtobuf", "http://collector:4318", "traces", "http://collector:4318/v1/traces")]
    [InlineData("HttpProtobuf", "https://otlp.example.org/otlp/", "metrics", "https://otlp.example.org/otlp/v1/metrics")]
    public void HttpProtobuf_AddsEachSignalsPath(string protocol, string endpoint, string signal, string expected)
    {
        var options = new TelemetryOptions { OtlpEndpoint = endpoint, OtlpProtocol = Enum.Parse<TelemetryProtocol>(protocol) };

        options.EndpointFor(signal).ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData("Telemetry:OtlpEndpoint", "otel-collector:4317", "Telemetry:OtlpEndpoint")]
    [InlineData("Telemetry:OtlpEndpoint", "ftp://collector", "Telemetry:OtlpEndpoint")]
    [InlineData("Telemetry:OtlpEndpoint", "http://user:pass@collector:4317", "Telemetry:OtlpEndpoint")]
    [InlineData("Telemetry:TraceSampleRatio", "1.5", "Telemetry:TraceSampleRatio")]
    [InlineData("Telemetry:TraceSampleRatio", "-0.1", "Telemetry:TraceSampleRatio")]
    public void InvalidSettings_FailValidation(string key, string value, string expected)
    {
        using var services = Build(new() { ["Telemetry:OtlpEndpoint"] = "http://collector:4317", [key] = value });

        var act = () => services.GetRequiredService<IOptions<TelemetryOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain(expected);
    }

    [Theory]
    [InlineData(AppRole.Api, "arxtic-api")]
    [InlineData(AppRole.Worker, "arxtic-worker")]
    [InlineData(AppRole.All, "arxtic")]
    public void TheServiceName_FollowsTheRole(AppRole role, string expected)
    {
        TelemetryServiceCollectionExtensions.DefaultServiceName(role).Should().Be(expected);
    }

    [Fact]
    public void ARequestSpan_KeepsTheRouteTemplate_NotThePathOrQuery()
    {
        using var activity = new Activity("GET");
        activity.SetTag("url.path", "/api/public/s3cr3t-share-token");
        activity.SetTag("url.query", "?key=s3cr3t");
        var context = new DefaultHttpContext();
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("api/public/{token}"), 0, null, null));

        TelemetryServiceCollectionExtensions.KeepRouteOnly(activity, context.Response);

        activity.GetTagItem("url.path").Should().Be("/api/public/{token}");
        activity.GetTagItem("url.query").Should().BeNull();
    }

    [Fact]
    public void ARequestNoRouteMatched_KeepsNoPath()
    {
        using var activity = new Activity("GET");
        activity.SetTag("url.path", "/api/hooks/s3cr3t");

        TelemetryServiceCollectionExtensions.KeepRouteOnly(activity, new DefaultHttpContext().Response);

        activity.GetTagItem("url.path").Should().BeNull();
    }

    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddArxticTelemetry(configuration, new AppOptions { Role = AppRole.Worker });
        return services.BuildServiceProvider();
    }
}
