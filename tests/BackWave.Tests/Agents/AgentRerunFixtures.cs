using System.Reflection;
using System.Runtime.ExceptionServices;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed record RerunState(int Worked, bool Propose = false, string? Outcome = null, bool Delay = false);

/// <summary>
/// What each call of <see cref="RerunAgent.Work"/> does before it returns, one step per call in order: wait for
/// a release that ignores the token, wait until the token fires, wait for whichever of the two comes first, or
/// throw. A call past the last step returns at once.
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

    public RerunGate ReleaseOrHonorTheToken()
    {
        lock (_steps)
        {
            _steps.Enqueue(async token => await await Task.WhenAny(Release.Task, Task.Delay(Timeout.Infinite, token)));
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

/// <summary>
/// Works once, then proposes a refund or delays when the state says so, then finishes, noting how the refund
/// ended. Each node notes the capabilities revoked for its execution.
/// </summary>
[Agent("rerunner", Requires = ["payments.refund"])]
public partial class RerunAgent(NodeLog log, RerunGate gate)
{
    [AgentNode(Start = true)]
    public async Task<NodeResult<RerunState>> Work(RerunState state, AgentContext context)
    {
        log.Ran(context);
        NoteRevoked(context);
        await gate.EnterAsync(context.CancellationToken);
        var worked = state with { Worked = state.Worked + 1 };
        return state switch
        {
            { Propose: true } => Effect(worked, new IssueRefund("order-9", 40m), then: Next.Finish),
            { Delay: true } => Delay(TimeSpan.FromMinutes(1), Next.Finish(worked)),
            _ => Next.Finish(worked),
        };
    }

    [AgentNode]
    public NodeResult<RerunState> Finish(RerunState state, AgentContext context)
    {
        log.Ran(context);
        NoteRevoked(context);
        var outcome = context.Outcome<RefundReceipt>() switch
        {
            EffectOutcome<RefundReceipt>.Succeeded succeeded => $"succeeded {succeeded.Result.RefundId}",
            EffectOutcome<RefundReceipt>.Denied denied => $"denied: {denied.Reason}",
            EffectOutcome<RefundReceipt>.Unknown unknown => $"unknown: {unknown.Reason}",
            _ => "no effect",
        };
        return Complete(state with { Outcome = outcome });
    }

    /// <summary>The note a node execution leaves of the capabilities revoked for it.</summary>
    public static string RevokedNote(Guid execution, IEnumerable<string> revoked) => $"{execution:D} revoked [{string.Join(",", revoked)}]";

    private void NoteRevoked(AgentContext context) => log.Note(RevokedNote(context.ExecutionId, context.Revoked));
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
