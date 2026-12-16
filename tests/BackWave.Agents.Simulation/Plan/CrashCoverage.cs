using System.Globalization;
using System.Text;
using BackWave.Agents.Simulation.Harness;

namespace BackWave.Agents.Simulation.Plan;

/// <summary>
/// The crashes a set of runs applied, counted by what the attempt was doing, where it stopped, and how, against
/// the cells every attempt of a kind reaches. A pump-side point takes only a kill.
/// </summary>
internal static class CrashCoverage
{
    private static readonly FaultPoint[] Pump = [FaultPoint.BeforeOutcomeWrite, FaultPoint.OutcomeAckLost];

    /// <summary>
    /// The points every attempt of a kind reaches. A node that makes no scripted call (a join, a delayed
    /// report, a collector) has no call points, and only a node with a successor appends. A roll-over reads no
    /// control. A control-held attempt counts as one from the hold on, so its earlier points count under the work it
    /// started as.
    /// </summary>
    public static readonly IReadOnlyDictionary<SlotKind, FaultPoint[]> Reached = new Dictionary<SlotKind, FaultPoint[]>
    {
        [SlotKind.Node] =
        [
            FaultPoint.SlotStart, FaultPoint.AfterParentRead, FaultPoint.AfterControlRead, FaultPoint.BeforeStateRead, FaultPoint.InCall,
            FaultPoint.AfterCall, FaultPoint.AfterStatePut, FaultPoint.BeforeAppend, FaultPoint.AfterAppend, .. Pump,
        ],
        [SlotKind.Branch] =
        [
            FaultPoint.SlotStart, FaultPoint.AfterParentRead, FaultPoint.AfterControlRead, FaultPoint.BeforeStateRead, FaultPoint.InCall,
            FaultPoint.AfterCall, FaultPoint.AfterStatePut, .. Pump,
        ],
        [SlotKind.Join] =
        [
            FaultPoint.SlotStart, FaultPoint.AfterParentRead, FaultPoint.AfterControlRead, FaultPoint.BeforeStateRead, FaultPoint.AfterStatePut,
            FaultPoint.BeforeAppend, FaultPoint.AfterAppend, .. Pump,
        ],
        [SlotKind.Fork] = [FaultPoint.SlotStart, FaultPoint.AfterParentRead, FaultPoint.AfterControlRead, FaultPoint.BeforeAppend, FaultPoint.AfterAppend, .. Pump],
        [SlotKind.Release] = [FaultPoint.SlotStart, FaultPoint.AfterParentRead, FaultPoint.AfterControlRead, FaultPoint.BeforeAppend, FaultPoint.AfterAppend, .. Pump],
        [SlotKind.Delayed] =
        [
            FaultPoint.SlotStart, FaultPoint.AfterParentRead, FaultPoint.AfterControlRead, FaultPoint.BeforeStateRead, FaultPoint.AfterStatePut, .. Pump,
        ],
        [SlotKind.Wait] =
        [
            FaultPoint.SlotStart, FaultPoint.AfterParentRead, FaultPoint.AfterControlRead, FaultPoint.AfterInboxDecision, FaultPoint.BeforeStateRead,
            FaultPoint.AfterStatePut, FaultPoint.BeforeAppend, FaultPoint.AfterAppend, .. Pump,
        ],
        [SlotKind.ControlHeld] = [FaultPoint.AfterInboxDecision, .. Pump],
        [SlotKind.Resumed] = [FaultPoint.SlotStart, FaultPoint.AfterParentRead, FaultPoint.AfterControlRead, .. Pump],
        [SlotKind.RollOver] = [FaultPoint.SlotStart, FaultPoint.AfterParentRead, FaultPoint.BeforeAppend, FaultPoint.AfterAppend, .. Pump],
        [SlotKind.SweepFirstPass] = [FaultPoint.SlotStart, FaultPoint.AfterSweepPage, .. Pump],
        [SlotKind.SweepSecondPass] = [FaultPoint.SlotStart, FaultPoint.AfterSweepPage, .. Pump],
        [SlotKind.SweepResume] = [FaultPoint.SlotStart, FaultPoint.AfterSweepPage, .. Pump],
    };

    /// <summary>
    /// The sweep passes that mark run segments. The crash after a mark is drawn from a stream of its own, not aimed
    /// at one of <see cref="Reached"/>, so adding it left every other crash a seed draws as it was.
    /// </summary>
    public static readonly SlotKind[] Marking = [SlotKind.SweepFirstPass, SlotKind.SweepSecondPass];

    /// <summary>Every cell the battery must crash at least once.</summary>
    public static IEnumerable<(SlotKind Kind, FaultPoint Point, CrashKind Crash)> Cells
        => from kind in Enum.GetValues<SlotKind>()
           from point in Enum.GetValues<FaultPoint>()
           where Reaches(kind, point)
           from crash in Enum.GetValues<CrashKind>()
           where FaultLegality.IsLegal(point, crash)
           select (kind, point, crash);

    private static bool Reaches(SlotKind kind, FaultPoint point)
        => (Reached.TryGetValue(kind, out var points) && points.Contains(point)) || (point == FaultPoint.AfterSegmentMark && Marking.Contains(kind));

    public static Dictionary<(SlotKind Kind, FaultPoint Point, CrashKind Crash), int> Tally(IEnumerable<RealizedCrash> crashes)
        => crashes.GroupBy(c => (c.Kind, c.Point, c.Crash)).ToDictionary(g => g.Key, g => g.Count());

    /// <summary>One row per kind, one column per point, each cell kills/zombies(/failures); a cell the kind must reach and never crashed reads <c>0!</c>.</summary>
    public static string Table(Dictionary<(SlotKind Kind, FaultPoint Point, CrashKind Crash), int> tally)
    {
        var points = Enum.GetValues<FaultPoint>();
        var text = new StringBuilder($"{"kind",-16}" + string.Concat(points.Select(p => $" {Short(p),7}")) + "\n");
        foreach (var kind in Enum.GetValues<SlotKind>())
        {
            text.Append($"{kind,-16}");
            foreach (var point in points)
            {
                var reached = Reaches(kind, point);
                var cell = string.Join('/', Enum.GetValues<CrashKind>().Where(crash => FaultLegality.IsLegal(point, crash)).Select(crash =>
                    tally.GetValueOrDefault((kind, point, crash)) is var count && count == 0 && reached ? "0!" : count.ToString(CultureInfo.InvariantCulture)));
                text.Append($" {cell,7}");
            }
            text.Append('\n');
        }
        return text.ToString();
    }

    private static string Short(FaultPoint point) => point == FaultPoint.AfterSweepPage ? "Page" : string.Concat(point.ToString().Where(char.IsUpper));
}
