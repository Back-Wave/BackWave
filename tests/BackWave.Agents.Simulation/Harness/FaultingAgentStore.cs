using BackWave.Agents.Simulation.Plan;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Harness;

/// <summary>
/// One process's view of the shared store. It traces each call and its answer, records what the process saw,
/// stops the calls of a halted process, and applies the crashes the Fault Map puts at the store-side points:
/// around the reads and writes of a slot's handler, after each page a control sweep pages and each run segment a
/// cancel sweep marks, and at the pump's outcome write.
/// </summary>
internal sealed class FaultingAgentStore(SabotageStore inner, SimProcess process, AgentSimulation simulation)
    : ForwardingStore<SabotageStore>(inner)
{
    internal static readonly Dictionary<string, (FaultPoint? Before, FaultPoint? After)> Points = new()
    {
        [nameof(GetJobOutputAsync)] = (null, FaultPoint.AfterParentRead),
        [nameof(GetJobOutputsAsync)] = (null, FaultPoint.AfterParentRead),
        [nameof(ReadControlEpochAsync)] = (null, FaultPoint.AfterControlRead),
        [nameof(ReadControlsAsync)] = (null, FaultPoint.AfterControlRead),
        [nameof(DecideAsync)] = (null, FaultPoint.AfterInboxDecision),
        [nameof(HoldAsync)] = (null, FaultPoint.AfterInboxDecision),
        [nameof(GetStateBlobAsync)] = (FaultPoint.BeforeStateRead, null),
        [nameof(PutStateBlobAsync)] = (null, FaultPoint.AfterStatePut),
        [nameof(EnqueueWorkflowAsync)] = (FaultPoint.BeforeAppend, FaultPoint.AfterAppend),
        [nameof(ContinueRunAsync)] = (FaultPoint.BeforeAppend, FaultPoint.AfterAppend),
    };

    protected override async ValueTask<T> Call<T>(string method, object?[] arguments, Func<ValueTask<T>> inner)
    {
        var handler = HandlerRecord.Current;
        var points = await BeforeAsync(handler, method);
        var ackLost = handler is null ? OutcomeWriteFaults(method, arguments) : null;
        var line = simulation.Trace.Count;
        simulation.Trace.Line(simulation.Now, $"{Who(handler)} {method}({SimTrace.Of(arguments)})");
        var result = await inner();
        simulation.Trace.Line(simulation.Now, $"  = {SimTrace.Of(result)}");
        simulation.Record.Saw(process, method, arguments, result, simulation.Now, line);
        if (ackLost is not null)
        {
            simulation.Crash(process, ackLost);
            throw simulation.Halted(process);
        }
        if (handler is not null && result is WaitDecision.Held { Hold.Reason: not HoldReason.Wait } && method == nameof(HoldAsync))
        {
            handler.Kind = SlotKind.ControlHeld;
        }
        if (handler is { Kind: var kind } && kind.IsSweep() && method == nameof(MarkWorkflowCancelledWhileActiveAsync) && result is ControlCancelResult.Cancelled)
        {
            await simulation.ConsultMarkAsync(handler);
        }
        if (handler is not null && points.After is { } after)
        {
            await simulation.ConsultAsync(handler, after);
        }
        if (handler is not null && method is nameof(GetJobOutputAsync) or nameof(GetJobOutputsAsync) or nameof(GetStateBlobAsync))
        {
            handler.PastParentRead = true;
        }
        return result;
    }

    protected override async ValueTask Call(string method, object?[] arguments, Func<ValueTask> inner)
    {
        var handler = HandlerRecord.Current;
        var points = await BeforeAsync(handler, method);
        simulation.Trace.Line(simulation.Now, $"{Who(handler)} {method}({SimTrace.Of(arguments)})");
        await inner();
        if (handler is not null && points.After is { } after)
        {
            await simulation.ConsultAsync(handler, after);
        }
    }

    private async ValueTask<(FaultPoint? Before, FaultPoint? After)> BeforeAsync(HandlerRecord? handler, string method)
    {
        await simulation.GateAsync(process, handler);
        if (handler is { Kind: var kind } && kind.IsSweep() && method is nameof(FindRunsAsync) or nameof(FindControlHoldsAsync) && handler.Pages++ > 0)
        {
            await simulation.ConsultAsync(handler, FaultPoint.AfterSweepPage, $"/page{handler.Pages - 1}");
        }
        var points = Points.GetValueOrDefault(method);
        if (handler is not null && points.Before is { } before)
        {
            await simulation.ConsultAsync(handler, before);
        }
        return points;
    }

    /// <summary>
    /// Consults the two pump-side points for each slot row of an outcome write. A crash before the write stops
    /// the process with nothing written. A lost ack, returned here, lets the write land and stops the process after it.
    /// </summary>
    private CrashFault? OutcomeWriteFaults(string method, object?[] arguments)
    {
        IReadOnlyList<(Guid JobId, int Attempt)> rows = method switch
        {
            nameof(ReportOutcomesAsync) => [.. ((IReadOnlyList<OutcomeReport>)arguments[0]!).Select(r => (r.JobId, r.Attempt))],
            nameof(ReportOutcomeAsync) => [((Guid)arguments[0]!, (int)arguments[2]!)],
            _ => [],
        };
        foreach (var (jobId, attempt) in rows)
        {
            if (simulation.PumpCrash(jobId, attempt, FaultPoint.BeforeOutcomeWrite) is { } crash)
            {
                simulation.Crash(process, crash);
                throw simulation.Halted(process);
            }
        }
        CrashFault? ackLost = null;
        foreach (var (jobId, attempt) in rows)
        {
            ackLost ??= simulation.PumpCrash(jobId, attempt, FaultPoint.OutcomeAckLost);
        }
        return ackLost;
    }

    private string Who(HandlerRecord? handler) => handler is null ? process.Name : $"{process.Name} {handler.Label} a{handler.Attempt}";
}
