using System.Reflection;
using System.Runtime.ExceptionServices;
using BackWave.Pro.Agents;
using BackWave.Storage;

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

/// <summary>Every store surface the agent operator uses, so that one proxy can stand in for the store.</summary>
public interface IAgentStoreSurface : IJobStore, IStateBlobStore, IRunIndexStore, ISignalInboxStore, IAgentControlStore, IGovernanceAuditStore, IBudgetStore;

/// <summary>A store that calls a hook with the name of each method before it passes the call on, so a test can watch a call or fail it.</summary>
public class StoreSpy : DispatchProxy
{
    private object _inner = null!;
    private Action<string> _before = null!;

    public static IAgentStoreSurface Wrap(IJobStore inner, Action<string> before)
    {
        var proxy = Create<IAgentStoreSurface, StoreSpy>();
        var spy = (StoreSpy)(object)proxy;
        (spy._inner, spy._before) = (inner, before);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        _before(targetMethod!.Name);
        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException e)
        {
            ExceptionDispatchInfo.Throw(e.InnerException!);
            throw;
        }
    }
}
