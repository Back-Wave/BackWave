using System.Diagnostics;
using BackWave.Diagnostics;

namespace BackWave.Benchmarks.Diagnostics;

/// <summary>
/// Records the largest claim a BackWave pump made while it listens. It reads the claimed count off each
/// BackWave claim span, so it reports the batch that ran after every clamp, not the batch the options ask for.
/// It samples only the claim span, one per poll, so the job spans stay off.
/// </summary>
internal sealed class ClaimSizeRecorder : IDisposable
{
    private const string ClaimSpan = "receive";
    private const string ClaimedCountTag = "backwave.claimed_count";

    private readonly ActivityListener _listener;
    private int _largest;

    public ClaimSizeRecorder()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == BackWaveDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => options.Name == ClaimSpan
                ? ActivitySamplingResult.AllDataAndRecorded
                : ActivitySamplingResult.None,
            ActivityStopped = Record,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>The most jobs one claim returned since this recorder started, or 0 when no claim returned a job.</summary>
    public int Largest => Volatile.Read(ref _largest);

    public void Dispose() => _listener.Dispose();

    private void Record(Activity activity)
    {
        if (activity.GetTagItem(ClaimedCountTag) is not int claimed)
        {
            return;
        }
        var seen = Volatile.Read(ref _largest);
        while (claimed > seen)
        {
            var previous = Interlocked.CompareExchange(ref _largest, claimed, seen);
            if (previous == seen)
            {
                return;
            }
            seen = previous;
        }
    }
}
