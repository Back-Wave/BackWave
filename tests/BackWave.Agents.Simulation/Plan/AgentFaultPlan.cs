using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Pro.Agents;
using BackWave.Storage;
using DeterministicRandom = BackWave.Tests.Simulation.DeterministicRandom;

namespace BackWave.Agents.Simulation.Plan;

/// <summary>
/// One simulation: the frozen <see cref="AgentScenario"/> and the Fault Map, the ordered faults and values the
/// run consults. A replay of the same plan runs the same steps.
/// </summary>
internal sealed record AgentFaultPlan(AgentScenario Scenario, IReadOnlyList<FaultEntry> FaultMap)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static AgentFaultPlan FromJson(string json)
        => JsonSerializer.Deserialize<AgentFaultPlan>(json, Json) ?? throw new InvalidDataException("The plan JSON is empty.");
}

/// <summary>
/// What a seed simulates: how many nodes, how many slots each runs at once, how long, and which runs.
/// <paramref name="NodesPerSegment"/> is how many node executions a run makes in one segment, or null for the agent
/// default.
/// </summary>
internal sealed record AgentScenario(ulong Seed, int Nodes, int PoolSize, TimeSpan Horizon, IReadOnlyList<RunStart> Runs, int? NodesPerSegment = null)
{
    public static AgentScenario Generate(ulong seed)
    {
        var random = new DeterministicRandom(seed);
        return new AgentScenario(
            seed,
            Nodes: 2 + random.Next(2),
            PoolSize: 1 + random.Next(2),
            Horizon: TimeSpan.FromMinutes(4),
            Runs:
            [
                new RunStart(SimAgentKind.Loop, 3 + random.Next(3)),
                new RunStart(SimAgentKind.FanOut, FanOutWidth(random)),
                new RunStart(SimAgentKind.CollectWithDeadline, 2),
                new RunStart(SimAgentKind.CollectWithoutDeadline, 2),
                new RunStart(SimAgentKind.Graph, 1),
                new RunStart(SimAgentKind.LoopGraph, 1),
            ],
            DrawNodesPerSegment(seed));
    }

    /// <summary>
    /// The scenario <paramref name="seed"/> generated before the loop graph run joined each scenario. That run shifts
    /// the interleaving of every seed, so a test that pins a race found before it replays this scenario.
    /// </summary>
    public static AgentScenario GenerateWithoutTheLoopGraph(ulong seed)
    {
        var scenario = Generate(seed);
        return scenario with { Runs = [.. scenario.Runs.Where(start => start.Agent != SimAgentKind.LoopGraph)] };
    }

    /// <summary>
    /// 1 to 8 in half the seeds, so their runs can roll over, and null in the rest. It draws from a stream of its own,
    /// so it moves no other draw of the seed.
    /// </summary>
    private static int? DrawNodesPerSegment(ulong seed)
    {
        var random = new DeterministicRandom(seed ^ 0x5E67_0000_0000_0000UL);
        return random.Next(2) == 0 ? 1 + random.Next(8) : null;
    }

    /// <summary>Two or three branches, or, one time in four, four up to as many as a fan-out allows.</summary>
    private static int FanOutWidth(DeterministicRandom random)
    {
        var narrow = 2 + random.Next(2);
        return random.Next(4) == 0 ? 4 + random.Next(NodeResult<object>.FanOut.MaxBranches - 3) : narrow;
    }
}

/// <summary>
/// A run the scenario starts. <paramref name="Size"/> is the loop's steps, the fan-out's branches, or the signals a
/// collector wants. The graph does not read it.
/// </summary>
internal sealed record RunStart(SimAgentKind Agent, int Size);

internal enum SimAgentKind
{
    Loop,
    FanOut,
    CollectWithDeadline,
    CollectWithoutDeadline,

    /// <summary>The agent graph: a step, a branch with an arm that ends the run, and a step under a second name.</summary>
    Graph,

    /// <summary>The looping agent graph: a step and a branch, repeated until a condition holds or for at most three passes, with a wait between passes.</summary>
    LoopGraph,

    /// <summary>Breaks the first determinism guard: its node awaits a task the harness does not own.</summary>
    ForeignAwait,

    /// <summary>Breaks the second determinism guard: its node writes a random id into its state.</summary>
    RandomState,
}

/// <summary>
/// One entry of the Fault Map. Each has a stable key, so a replay finds the entry a consult asks for. A slot is
/// named by its lineage path: the run index, then the label of each slot that appended it, for example
/// <c>r0/next/next/branch:b</c>.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "fault")]
[JsonDerivedType(typeof(CrashFault), "crash")]
[JsonDerivedType(typeof(CallFault), "call")]
[JsonDerivedType(typeof(SignalFault), "signal")]
[JsonDerivedType(typeof(ControlFault), "control")]
[JsonDerivedType(typeof(JoinCancelFault), "join-cancel")]
[JsonDerivedType(typeof(RestartFault), "restart")]
[JsonDerivedType(typeof(CleanupFault), "cleanup")]
internal abstract record FaultEntry
{
    public abstract string Key { get; }
}

/// <summary>
/// Stops the process that runs attempt <paramref name="Attempt"/> of the slot at <paramref name="Path"/> when
/// it reaches <paramref name="Point"/>. A zombie resumes after <paramref name="ResumeAfter"/>. A killed node
/// restarts as a new process after it, or, when it is null, only at a restart or in the settle phase.
/// </summary>
internal sealed record CrashFault(string Path, int Attempt, FaultPoint Point, CrashKind Crash, TimeSpan? ResumeAfter) : FaultEntry
{
    [JsonIgnore]
    public override string Key => KeyOf(Path, Attempt, Point);

    public static string KeyOf(string path, int attempt, FaultPoint point) => $"crash {path} a{attempt} {point}";
}

/// <summary>Scripted call <paramref name="Index"/> of an attempt answers <paramref name="Value"/> after <paramref name="Latency"/>.</summary>
internal sealed record CallFault(string Path, int Attempt, int Index, int Value, TimeSpan Latency) : FaultEntry
{
    [JsonIgnore]
    public override string Key => KeyOf(Path, Attempt, Index);

    public static string KeyOf(string path, int attempt, int index) => $"call {path} a{attempt} #{index}";
}

/// <summary>A client posts a signal to run <paramref name="Run"/> at <paramref name="At"/> after the start.</summary>
internal sealed record SignalFault(TimeSpan At, int Run, string DedupeKey, string Payload) : FaultEntry
{
    [JsonIgnore]
    public override string Key => $"signal r{Run} {DedupeKey} @{At.Ticks}";
}

/// <summary>
/// An operator applies <paramref name="Verb"/> to run <paramref name="Run"/> at <paramref name="At"/> after the
/// start, and ends it <paramref name="EndAfter"/> later, or in the settle phase if that comes first or it is null.
/// A cancel with no <paramref name="EndAfter"/> is never lifted. <paramref name="Scope"/> names what the control covers, and for an execution,
/// <paramref name="Target"/> picks one of the run's pending executions at the apply, or for a branch, the branch.
/// </summary>
internal sealed record ControlFault(TimeSpan At, int Run, ControlVerb Verb, TimeSpan? EndAfter, SimControlScope Scope = SimControlScope.Run, int Target = 0)
    : FaultEntry
{
    [JsonIgnore]
    public override string Key => Scope switch
    {
        SimControlScope.Run => $"control r{Run} {Verb} @{At.Ticks}",
        SimControlScope.Execution => $"control r{Run} {Verb} execution#{Target} @{At.Ticks}",
        _ => $"control r{Run} {Verb} {Scope} @{At.Ticks}",
    };
}

/// <summary>What a control of the simulation covers.</summary>
internal enum SimControlScope
{
    /// <summary>The run itself.</summary>
    Run,

    /// <summary>One pending execution of the run.</summary>
    Execution,

    /// <summary>Every run that starts with the run's team attribute.</summary>
    Attribute,

    /// <summary>
    /// One branch of the fan-out that the run's pending start node appends, by the execution id the branch will have,
    /// so the control is in place before the branch starts.
    /// </summary>
    Branch,
}

/// <summary>
/// An operator applies an Execution Cancel to the pending join of fan-out run <paramref name="Run"/> at
/// <paramref name="At"/> after the start. It is vetoed when the run has no pending join then.
/// </summary>
internal sealed record JoinCancelFault(TimeSpan At, int Run) : FaultEntry
{
    [JsonIgnore]
    public override string Key => $"join-cancel r{Run} @{At.Ticks}";
}

internal sealed record CleanupFault(TimeSpan At) : FaultEntry
{
    [JsonIgnore]
    public override string Key => $"cleanup @{At.Ticks}";
}

/// <summary>Node <paramref name="Node"/> starts again as a new process at <paramref name="At"/> after the start, if it is dead.</summary>
internal sealed record RestartFault(TimeSpan At, int Node) : FaultEntry
{
    [JsonIgnore]
    public override string Key => $"restart n{Node} @{At.Ticks}";
}
