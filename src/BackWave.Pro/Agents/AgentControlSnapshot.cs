using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// This process's copy of the active controls of one store, and the epoch it was read at. A read older than
/// <see cref="MaxAge"/> checks the epoch first and reads the rows again only when it moved, so a control
/// committed at t holds at every read from t + <see cref="MaxAge"/>. The age is elapsed time, so a step of
/// the wall clock does not stretch it. A control written through this process makes every copy older than
/// its epoch stale at once, and a read that started before the write cannot bring an older copy back.
/// </summary>
internal sealed class AgentControlSnapshot
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(5);

    private static readonly ConditionalWeakTable<IAgentControlStore, AgentControlSnapshot> PerStore = new();

    private readonly IAgentControlStore _store;
    private Entry? _current;
    private long _minimumEpoch;

    private AgentControlSnapshot(IAgentControlStore store) => _store = store;

    public static AgentControlSnapshot For(IAgentControlStore store) => PerStore.GetValue(store, s => new AgentControlSnapshot(s));

    /// <summary>
    /// The active controls, read at most <see cref="MaxAge"/> ago as <paramref name="clock"/> measures elapsed
    /// time, or, when <paramref name="fresh"/>, checked against the store now.
    /// </summary>
    public async ValueTask<ControlSet> ReadAsync(TimeProvider clock, bool fresh, CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref _current);
        if (!fresh && current is not null && current.Controls.Epoch >= Interlocked.Read(ref _minimumEpoch)
            && clock.GetElapsedTime(current.CheckedAt) is var age && age >= TimeSpan.Zero && age < MaxAge)
        {
            return current.Controls;
        }
        var checkedAt = clock.GetTimestamp();
        var epoch = await _store.ReadControlEpochAsync(cancellationToken).ConfigureAwait(false);
        var controls = current?.Controls.Epoch == epoch
            ? current.Controls
            : await _store.ReadControlsAsync(cancellationToken).ConfigureAwait(false);
        Keep(new Entry(controls, checkedAt));
        return controls;
    }

    /// <summary>Makes every copy older than <paramref name="epoch"/>, the epoch after a local write, stale.</summary>
    public void Invalidate(long epoch)
    {
        var seen = Interlocked.Read(ref _minimumEpoch);
        while (seen < epoch && Interlocked.CompareExchange(ref _minimumEpoch, epoch, seen) is var now && now != seen)
        {
            seen = now;
        }
    }

    /// <summary>Stores <paramref name="entry"/> unless the stored copy has a higher epoch.</summary>
    private void Keep(Entry entry)
    {
        var seen = Volatile.Read(ref _current);
        while ((seen is null || seen.Controls.Epoch <= entry.Controls.Epoch)
               && Interlocked.CompareExchange(ref _current, entry, seen) is var now && now != seen)
        {
            seen = now;
        }
    }

    private sealed record Entry(ControlSet Controls, long CheckedAt);
}
