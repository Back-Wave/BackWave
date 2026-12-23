using System.Reflection;
using System.Runtime.ExceptionServices;
using BackWave.Storage;

namespace BackWave.Sqlite.Tests;

/// <summary>Every store capability an Agents job reads or writes through.</summary>
public interface IAgentsStore
    : IJobStore, IAgentControlStore, IRunIndexStore, ISignalInboxStore, IStateBlobStore, IRunContinuationStore, IBudgetStore, IGovernanceAuditStore;

/// <summary>
/// A store that forwards every call to the SQLite store and runs <see cref="AroundMark"/> around each cancel mark,
/// so a test can commit a roll-over between a sweep's read of the run's segments and its mark.
/// </summary>
public class MarkHookedStore : DispatchProxy
{
    private SqliteJobStore _inner = null!;

    public Func<Func<Task<ControlCancelResult>>, Task<ControlCancelResult>> AroundMark { get; private set; } = mark => mark();

    public static IAgentsStore Wrap(SqliteJobStore inner, Func<Func<Task<ControlCancelResult>>, Task<ControlCancelResult>> aroundMark)
    {
        var proxy = Create<IAgentsStore, MarkHookedStore>();
        var hooked = (MarkHookedStore)(object)proxy;
        (hooked._inner, hooked.AroundMark) = (inner, aroundMark);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name == nameof(IAgentControlStore.MarkWorkflowCancelledWhileActiveAsync))
        {
            return new ValueTask<ControlCancelResult>(AroundMark(() => ((ValueTask<ControlCancelResult>)Forward(targetMethod, args)!).AsTask()));
        }
        return Forward(targetMethod, args);
    }

    private object? Forward(MethodInfo targetMethod, object?[]? args)
    {
        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }
}
