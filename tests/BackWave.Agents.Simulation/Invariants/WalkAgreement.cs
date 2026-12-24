using BackWave.Agents.Simulation.Harness;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Invariants;

internal sealed class WalkAgreement(AgentRunSummaryRefresher refresher)
{
    private readonly Dictionary<Guid, List<Guid>> _starts = [];
    private readonly Dictionary<Guid, RunSummaryWrite> _lastFullRead = [];

    public int Starts => _starts.Values.Sum(starts => starts.Count);

    public async Task<Finding?> CheckAsync(IReadOnlyList<Guid> runs, IReadOnlyCollection<ControlRow> active, DateTimeOffset now)
    {
        var full = await refresher.ReadPageAsync([.. runs.Select(runId => Row(runId, walkFrom: null))], active, now, CancellationToken.None);
        foreach (var walk in full)
        {
            if (walk.Outcome is WalkOutcome.Failed)
            {
                return Disagree(runs, walk.Row.RunId, $"the read of the whole run failed: {walk.Failure}");
            }
            if (walk is { Outcome: WalkOutcome.Read, Write: { } write })
            {
                _lastFullRead[walk.Row.RunId] = write;
                if (write.WalkFrom is { } start && Of(walk.Row.RunId) is var starts && !starts.Contains(start))
                {
                    starts.Add(start);
                }
            }
        }
        var expected = full.ToDictionary(walk => walk.Row.RunId);
        for (var round = 0; ; round++)
        {
            var rows = runs.Where(runId => Of(runId).Count > round).Select(runId => Row(runId, Of(runId)[round])).ToList();
            if (rows.Count == 0)
            {
                return null;
            }
            foreach (var walk in await refresher.ReadPageAsync(rows, active, now, CancellationToken.None))
            {
                if (Compare(expected[walk.Row.RunId], walk) is { } difference)
                {
                    return Disagree(runs, walk.Row.RunId, $"from walk start {walk.Row.WalkFrom:N} {difference}");
                }
            }
        }
    }

    private string? Compare(RunWalk full, RunWalk from)
    {
        if (from.Outcome is WalkOutcome.Failed)
        {
            return $"the read failed: {from.Failure}";
        }
        if (StopsShortOfTheRunsEnd(full))
        {
            return null;
        }
        var rowAfterAWholeRead = full.Outcome is WalkOutcome.Read ? full.Write : _lastFullRead.GetValueOrDefault(full.Row.RunId);
        return (rowAfterAWholeRead, from.Outcome, from.Write) switch
        {
            (_, WalkOutcome.Unreadable, _) when full.Outcome is WalkOutcome.Unreadable => null,
            ({ } write, WalkOutcome.Read, { } read) when read == write => null,
            (null, var outcome, _) => $"reads {outcome}, and the read of the whole run reads {full.Outcome} with no read before it",
            ({ } write, var outcome, var read) => $"reads {outcome} {Describe(read)}, the whole run reads {full.Outcome} {Describe(write)}",
        };
    }

    private static bool StopsShortOfTheRunsEnd(RunWalk full) => full.Projection is { EndsBeforeAPurgedSegment: true };

    private static string Describe(RunSummaryWrite? write)
        => write is null ? "nothing" : $"{write.Summary} due {write.DueAt:O} walk start {write.WalkFrom:N}";

    private List<Guid> Of(Guid runId) => _starts.TryGetValue(runId, out var starts) ? starts : _starts[runId] = [];

    private static DirtyRunSummary Row(Guid runId, Guid? walkFrom) => new(runId, "", 1, walkFrom);

    private static Finding Disagree(IReadOnlyList<Guid> runs, Guid runId, string detail)
    {
        var index = runs.ToList().IndexOf(runId);
        return new Finding(InvariantId.WalkAgreesWithFullRead, $"r{index}", $"r{index}: {detail}");
    }
}
