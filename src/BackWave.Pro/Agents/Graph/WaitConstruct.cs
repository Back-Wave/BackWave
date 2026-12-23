namespace BackWave.Pro.Agents;

internal sealed class WaitConstruct<TState, TSignal>(
    string name, string construct, TimeSpan? timeout, Func<TState, TSignal, TState> onSignal, AgentTimeoutPath<TState>? onTimeout)
    : GraphConstruct<TState>
    where TSignal : class, IAgentSignal
{
    public override string Name => "WaitFor";

    public override GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph)
    {
        var id = graph.Qualify(name);
        var timedOut = onTimeout?.End.Compile(next, graph) ?? next;
        var signal = PositionIds.TypeName(typeof(TSignal));
        GraphExit<TState> signalled = new(signal, next);
        graph.Positions.Add(new GraphPosition<TState>(id, null, construct, next, Run)
        {
            Exits = timeout is null && onTimeout is null
                ? [signalled]
                : [signalled, new(timeout is { } wait ? $"after {GraphRoutes.Describe(wait)}" : "timeout", timedOut)],
            Rename = $".WaitFor<{typeof(TSignal).Name}>(..., name: \"...\")",
            Kind = AgentPositionKind.Wait,
            TypeName = signal,
        });
        return new GraphRoute<TState>.To(id);

        ValueTask<NodeResult<TState>> Run(IServiceProvider services, TState state, AgentContext context)
            => ValueTask.FromResult(
                context.Signal<TSignal>() is { } signal ? GraphRoutes.Fold(id, onSignal, state, signal, () => context.Signal<TSignal>()!, next, context)
                : context.TimedOut ? GraphRoutes.After(id, timedOut, state, context)
                : NodeResult<TState>.Suspend.For<TSignal>(state, timeout));
    }

    public override void Check(List<string> problems)
    {
        if (timeout < TimeSpan.Zero)
        {
            problems.Add($"{construct} has the timeout {timeout}. A timeout is zero or more, or null to wait until the signal comes.");
        }
        if (ReservedSignalNames.Refusal(typeof(TSignal), TSignal.SignalName) is { } reserved)
        {
            problems.Add($"{construct} cannot wait for its signal. {reserved} Give the signal another name in its [AgentSignal(...)].");
        }
        if (onTimeout is null)
        {
            return;
        }
        if (timeout is null)
        {
            problems.Add($"{construct} has a timeout path but no timeout, so the path never runs. Give it a timeout, or remove onTimeout.");
        }
        onTimeout.End.Check($"The timeout path of {construct}", "a timeout path", problems);
        foreach (var inner in onTimeout.Constructs)
        {
            inner.Check(problems);
        }
    }
}
