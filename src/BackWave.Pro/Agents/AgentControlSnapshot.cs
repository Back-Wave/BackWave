using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// This process's copy of the active controls of one store, and the epoch it was read at. A read older than
/// <see cref="MaxAge"/> checks the epoch first and reads the rows again only when it moved, so a control
/// committed at t holds at every read from t + <see cref="MaxAge"/>. A control written through this process
/// drops the copy at once.
/// </summary>
internal sealed class AgentControlSnapshot
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(5);

    private static readonly ConditionalWeakTable<IAgentControlStore, AgentControlSnapshot> PerStore = new();

    private readonly IAgentControlStore _store;
    private Entry? _current;

    private AgentControlSnapshot(IAgentControlStore store) => _store = store;

    public static AgentControlSnapshot For(IAgentControlStore store) => PerStore.GetValue(store, s => new AgentControlSnapshot(s));

    /// <summary>The active controls, at most <see cref="MaxAge"/> older than <paramref name="now"/>.</summary>
    public async ValueTask<ControlSet> ReadAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref _current);
        if (current is not null && now >= current.CheckedAt && now - current.CheckedAt < MaxAge)
        {
            return current.Controls;
        }
        var epoch = await _store.ReadControlEpochAsync(cancellationToken).ConfigureAwait(false);
        var controls = current?.Controls.Epoch == epoch
            ? current.Controls
            : await _store.ReadControlsAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _current, new Entry(controls, now));
        return controls;
    }

    public void Invalidate() => Volatile.Write(ref _current, null);

    private sealed record Entry(ControlSet Controls, DateTimeOffset CheckedAt);
}
