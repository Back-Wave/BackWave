using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

public sealed record RerunState(int Worked, bool Propose = false, string? Outcome = null);

/// <summary>
/// What each call of <see cref="RerunAgent.Work"/> does before it returns, one step per call in order: wait for
/// a release that ignores the token, wait until the token fires, or throw. A call past the last step returns at once.
/// </summary>
public sealed class RerunGate
{
    private readonly Queue<Func<CancellationToken, Task>> _steps = new();

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RerunGate IgnoreTheToken()
    {
        lock (_steps)
        {
            _steps.Enqueue(_ => Release.Task);
        }
        return this;
    }

    public RerunGate HonorTheToken()
    {
        lock (_steps)
        {
            _steps.Enqueue(token => Task.Delay(Timeout.Infinite, token));
        }
        return this;
    }

    public RerunGate Fail()
    {
        lock (_steps)
        {
            _steps.Enqueue(_ => throw new InvalidOperationException("The work failed."));
        }
        return this;
    }

    public Task EnterAsync(CancellationToken cancellationToken)
    {
        Func<CancellationToken, Task>? step;
        lock (_steps)
        {
            _steps.TryDequeue(out step);
        }
        return step?.Invoke(cancellationToken) ?? Task.CompletedTask;
    }
}

/// <summary>Works once, or proposes a refund first, then finishes, noting how the refund ended.</summary>
[Agent("rerunner", Requires = ["payments.refund"])]
public partial class RerunAgent(NodeLog log, RerunGate gate)
{
    [AgentNode(Start = true)]
    public async Task<NodeResult<RerunState>> Work(RerunState state, AgentContext context)
    {
        log.Ran(context);
        await gate.EnterAsync(context.CancellationToken);
        var worked = state with { Worked = state.Worked + 1 };
        return state.Propose ? Effect(worked, new IssueRefund("order-9", 40m), then: Next.Finish) : Next.Finish(worked);
    }

    [AgentNode]
    public NodeResult<RerunState> Finish(RerunState state, AgentContext context)
    {
        log.Ran(context);
        var outcome = context.Outcome<RefundReceipt>() switch
        {
            EffectOutcome<RefundReceipt>.Succeeded succeeded => $"succeeded {succeeded.Result.RefundId}",
            EffectOutcome<RefundReceipt>.Denied denied => $"denied: {denied.Reason}",
            EffectOutcome<RefundReceipt>.Unknown unknown => $"unknown: {unknown.Reason}",
            _ => "no effect",
        };
        return Complete(state with { Outcome = outcome });
    }
}
