namespace BackWave.Benchmarks.Workload;

/// <summary>
/// The message one Wolverine enqueue sends: the same filler string and handler delay as the generated
/// <c>BenchJob</c>, plus the key the harness stamps its clocks against.
/// </summary>
/// <param name="Key">The harness-assigned identity of this enqueue, unique within a run.</param>
/// <param name="Payload">The fixed filler payload, carried to size the serialized message; unused by the body.</param>
/// <param name="DelayMs">Per-job handler delay in milliseconds; 0 is the noop framework-overhead ceiling.</param>
public sealed record WolverineBenchMessage(string Key, string Payload, int DelayMs);

/// <summary>
/// The single handler the Wolverine competitor drives, the twin of the harness's <c>BenchmarkJobs</c>: an optional
/// spin-free async delay, then a completion stamp.
/// </summary>
public static class WolverineBenchmarkHandler
{
    /// <summary>Runs one benchmark message.</summary>
    public static async Task Handle(WolverineBenchMessage message, CompletionLog completions, CancellationToken cancellationToken)
    {
        if (message.DelayMs > 0)
        {
            await Task.Delay(message.DelayMs, cancellationToken).ConfigureAwait(false);
        }

        completions.Record(message.Key);
    }
}
