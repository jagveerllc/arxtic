using System.Diagnostics.Metrics;
using Arxtic.Application.Common;

namespace Arxtic.Tests.TestSupport;

/// <summary>
/// Collects the measurements of Arxtic's meter that the test creating it makes (its async flow), not those of tests
/// running in parallel.
/// </summary>
public sealed class MetricsRecorder : IDisposable
{
    private static readonly AsyncLocal<MetricsRecorder?> Current = new();

    private readonly MeterListener _listener = new();
    private readonly List<Measurement> _measurements = [];

    public MetricsRecorder()
    {
        Current.Value = this;
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == ArxticTelemetry.Name)
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.Start();
    }

    /// <summary>Asks the observable instruments (gauges) for their values now.</summary>
    public void Collect() => _listener.RecordObservableInstruments();

    public sealed record Measurement(string Instrument, double Value, IReadOnlyDictionary<string, string?> Tags);

    public IReadOnlyList<Measurement> Of(string instrument)
    {
        lock (_measurements)
            return _measurements.Where(m => m.Instrument == instrument).ToList();
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (Current.Value != this)
            return;
        var copy = new Dictionary<string, string?>();
        foreach (var tag in tags)
            copy[tag.Key] = tag.Value?.ToString();
        lock (_measurements)
            _measurements.Add(new Measurement(instrument.Name, value, copy));
    }

    public void Dispose()
    {
        _listener.Dispose();
        Current.Value = null;
    }
}
