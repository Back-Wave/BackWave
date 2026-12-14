using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using BackWave.Diagnostics;

namespace BackWave.Hosting.Tests;

/// <summary>
/// Captures every BackWave meter measurement for ONE Wire Name, so a host running concurrently in
/// another test class cannot bleed into the assertions through the process-global meter.
/// </summary>
internal sealed class MeterCapture : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentBag<(string Name, double Value, Dictionary<string, object?> Tags)> _measurements = [];

    public MeterCapture(string wireName)
    {
        _listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == BackWaveDiagnostics.SourceName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
            if (Equals(map.GetValueOrDefault("messaging.destination.template"), wireName))
            {
                _measurements.Add((instrument.Name, value, map));
            }
        }
        _listener.SetMeasurementEventCallback<long>((i, v, t, _) => Record(i, v, t));
        _listener.SetMeasurementEventCallback<double>((i, v, t, _) => Record(i, v, t));
        _listener.Start();
    }

    public IEnumerable<(string Name, double Value, Dictionary<string, object?> Tags)> For(string instrument) =>
        _measurements.Where(m => m.Name == instrument);

    public double Sum(string instrument) => For(instrument).Sum(m => m.Value);

    public void Dispose() => _listener.Dispose();
}
