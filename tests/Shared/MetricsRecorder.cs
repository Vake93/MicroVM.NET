using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace MicroVM.Tests;

/// <summary>Listens to the library's meter, as an app's telemetry would, and keeps what it records.</summary>
internal sealed class MetricsRecorder : IDisposable
{
    public sealed record Measurement(
        string Name,
        double Value,
        IReadOnlyDictionary<string, object?> Tags
    );

    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<Measurement> _measurements = [];

    public ConcurrentDictionary<string, Instrument> Instruments { get; } = [];

    public MetricsRecorder()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name != "MicroVM")
                return;
            Instruments[instrument.Name] = instrument;
            listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<double>((i, value, tags, _) => Add(i, value, tags));
        _listener.SetMeasurementEventCallback<long>((i, value, tags, _) => Add(i, value, tags));
        _listener.Start();
    }

    private void Add(
        Instrument i,
        double value,
        ReadOnlySpan<KeyValuePair<string, object?>> tags
    ) =>
        _measurements.Enqueue(
            new Measurement(i.Name, value, new Dictionary<string, object?>(tags.ToArray()))
        );

    public IReadOnlyList<Measurement> Of(string name) =>
        [.. _measurements.Where(m => m.Name == name)];

    /// <summary>The current value of an observed metric, such as <c>microvm.vm.active</c>.</summary>
    public double Observe(string name)
    {
        _listener.RecordObservableInstruments();
        return Of(name)[^1].Value;
    }

    public void Dispose() => _listener.Dispose();
}
