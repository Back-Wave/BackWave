using BackWave.Core;

namespace BackWave.Storage;

internal sealed record PurgeRetention(TimeSpan? SucceededOrCancelled, TimeSpan? DeadLetteredOrQuarantined)
{
    public static readonly PurgeRetention None = new(null, null);

    public bool IsEmpty => SucceededOrCancelled is null && DeadLetteredOrQuarantined is null;

    public static PurgeRetention Shortest(IEnumerable<RetentionPolicy?> policies)
    {
        var configured = policies.OfType<RetentionPolicy>().ToList();
        return configured.Count == 0
            ? None
            : new PurgeRetention(configured.Min(p => p.KeepSucceeded), configured.Min(p => p.KeepDeadLettered));
    }

    public TimeSpan? For(TerminalStateClass stateClass) => stateClass switch
    {
        TerminalStateClass.SucceededOrCancelled => SucceededOrCancelled,
        TerminalStateClass.DeadLetteredOrQuarantined => DeadLetteredOrQuarantined,
        _ => null,
    };

    public IReadOnlyDictionary<TerminalStateClass, TimeSpan> ByClass()
    {
        var byClass = new Dictionary<TerminalStateClass, TimeSpan>();
        foreach (var stateClass in Enum.GetValues<TerminalStateClass>())
        {
            if (For(stateClass) is { } retention)
            {
                byClass[stateClass] = retention;
            }
        }
        return byClass;
    }

    public IEnumerable<(TerminalStateClass StateClass, TimeSpan SinceWrap)> SinceWrap(
        IEnumerable<PurgeWalkStatus> walks, DateTimeOffset now)
    {
        foreach (var walk in walks)
        {
            if (For(walk.StateClass) is { } retention && walk.SinceWrapAt(now, retention) is { } since)
            {
                yield return (walk.StateClass, since);
            }
        }
    }
}
