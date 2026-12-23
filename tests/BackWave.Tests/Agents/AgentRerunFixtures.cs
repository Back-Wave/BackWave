using System.Reflection;
using System.Runtime.ExceptionServices;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed record RerunState(int Worked, bool Propose = false, string? Outcome = null, bool Delay = false, bool FanOut = false, bool Wait = false);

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

    public RerunGate Proceed()
    {
        lock (_steps)
        {
            _steps.Enqueue(_ => Task.CompletedTask);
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
            { FanOut: true } => FanOut(Next.Finish(worked), ("a", Next.Branch(worked))),
            { Wait: true } => Suspend.For<Approve>(worked),
            _ => Next.Finish(worked),
        };
    }

    [AgentNode]
    public async Task<NodeResult<RerunState>> Branch(RerunState state, AgentContext context)
    {
        log.Ran(context);
        await gate.EnterAsync(context.CancellationToken);
        return Complete(state);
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

    public static string RevokedNote(Guid execution, IEnumerable<string> revoked) => $"{execution:D} revoked [{string.Join(",", revoked)}]";

    private void NoteRevoked(AgentContext context) => log.Note(RevokedNote(context.ExecutionId, context.Revoked));
}

/// <summary>Starts one <see cref="RerunAgent"/> child run from the same state, then completes once it ends.</summary>
[Agent("rerun-guardian", Requires = ["payments.refund"])]
public partial class RerunGuardianAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<RerunState> Start(RerunState state, AgentContext context)
    {
        log.Ran(context);
        return StartChild<RerunAgent, RerunState>(state, state, then: Next.Merge);
    }

    [AgentNode]
    public NodeResult<RerunState> Merge(RerunState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state);
    }
}

[Agent("rerun-spawner", Requires = ["payments.refund"])]
public partial class RerunSpawnerAgent(NodeLog log, RerunGate gate)
{
    [AgentNode(Start = true)]
    public async Task<NodeResult<RerunState>> Start(RerunState state, AgentContext context)
    {
        log.Ran(context);
        await gate.EnterAsync(context.CancellationToken);
        return StartChild<RerunAgent, RerunState>(state, state, then: Next.Merge);
    }

    [AgentNode]
    public NodeResult<RerunState> Merge(RerunState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state);
    }
}

public interface IAgentStoreSurfaceWithoutOutputBatch
    : IJobStore, IStateBlobStore, IRunIndexStore, ISignalInboxStore, IAgentControlStore, IGovernanceAuditStore, IBudgetStore, IRunContinuationStore,
    IAgentRunSummaryStore;

/// <summary>Every store surface the agent operator uses, so that one proxy can stand in for the store.</summary>
public interface IAgentStoreSurface : IAgentStoreSurfaceWithoutOutputBatch, IJobOutputBatchStore;

/// <summary>A store that calls a hook with the name of each method before it passes the call on, so a test can watch a call or fail it.</summary>
public class StoreSpy : DispatchProxy
{
    private object _inner = null!;
    private Action<string> _before = null!;

    public static IAgentStoreSurface Wrap(IJobStore inner, Action<string> before) => Wrap<IAgentStoreSurface>(inner, before);

    public static TSurface Wrap<TSurface>(IJobStore inner, Action<string> before)
        where TSurface : class, IJobStore
    {
        var proxy = Create<TSurface, StoreSpy>();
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
