using Microsoft.Extensions.Options;

namespace Arxtic.Api.Telemetry;

/// <summary>How the OTLP exporter talks to the collector.</summary>
public enum TelemetryProtocol
{
    /// <summary>OTLP over gRPC, usually port 4317.</summary>
    Grpc,

    /// <summary>OTLP over HTTP with protobuf bodies, usually port 4318; <c>/v1/traces</c> and <c>/v1/metrics</c> are added to the endpoint.</summary>
    HttpProtobuf,
}

/// <summary>
/// <c>Telemetry:*</c>: traces and metrics of the API and the worker, exported over OTLP to an OpenTelemetry collector.
/// Off until <see cref="OtlpEndpoint"/> is set.
/// </summary>
public sealed class TelemetryOptions
{
    public const string SectionName = "Telemetry";

    /// <summary>The collector's OTLP endpoint (an absolute http or https URL). Empty: no telemetry is collected.</summary>
    public string? OtlpEndpoint { get; set; }

    public TelemetryProtocol OtlpProtocol { get; set; } = TelemetryProtocol.Grpc;

    /// <summary>The share of traces kept, from 0 to 1 (a trace a caller already sampled is always kept).</summary>
    public double TraceSampleRatio { get; set; } = 1.0;

    /// <summary>The <c>service.name</c> reported; empty: <c>arxtic-api</c>, <c>arxtic-worker</c> or <c>arxtic</c> by <c>App:Role</c>.</summary>
    public string? ServiceName { get; set; }

    public bool Enabled => !string.IsNullOrWhiteSpace(OtlpEndpoint);

    /// <summary>The endpoint for one signal: with HttpProtobuf, the collector's base URL plus its path (<c>v1/traces</c>).</summary>
    public Uri EndpointFor(string signal)
    {
        var endpoint = OtlpEndpoint!.Trim();
        return OtlpProtocol == TelemetryProtocol.HttpProtobuf
            ? new Uri($"{endpoint.TrimEnd('/')}/v1/{signal}")
            : new Uri(endpoint);
    }
}

public sealed class TelemetryOptionsValidator : IValidateOptions<TelemetryOptions>
{
    public ValidateOptionsResult Validate(string? name, TelemetryOptions options)
    {
        var failures = new List<string>();
        if (options.Enabled
            && (!Uri.TryCreate(options.OtlpEndpoint!.Trim(), UriKind.Absolute, out var endpoint)
                || endpoint.Scheme is not ("http" or "https")
                || !string.IsNullOrEmpty(endpoint.UserInfo)))
        {
            failures.Add("Telemetry:OtlpEndpoint must be an absolute http or https URL without credentials, such as http://otel-collector:4317.");
        }

        if (!Enum.IsDefined(options.OtlpProtocol))
            failures.Add("Telemetry:OtlpProtocol must be Grpc or HttpProtobuf.");

        if (double.IsNaN(options.TraceSampleRatio) || options.TraceSampleRatio is < 0 or > 1)
            failures.Add("Telemetry:TraceSampleRatio must be between 0 and 1.");

        if (options.ServiceName is { } serviceName && serviceName.Length > 100)
            failures.Add("Telemetry:ServiceName must be at most 100 characters.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
