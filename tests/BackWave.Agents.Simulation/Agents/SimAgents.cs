using System.Text.Json.Serialization;
using BackWave.Agents.Simulation.Harness;
using BackWave.Pro.Agents;

namespace BackWave.Agents.Simulation.Agents;

internal sealed record LoopState(int Step, int Steps, List<int> Trail);

internal sealed record FanState(int Width, string? Branch, int Found, List<string> Joined);

internal sealed record CollectState(List<string> Tokens, int Wanted, int? PatienceSeconds, bool TimedOut);

internal sealed record RogueState(string Note);

[AgentSignal("answer")]
internal sealed partial record Answer(string Token);

[JsonSerializable(typeof(LoopState))]
[JsonSerializable(typeof(FanState))]
[JsonSerializable(typeof(CollectState))]
[JsonSerializable(typeof(RogueState))]
[JsonSerializable(typeof(Answer))]
internal sealed partial class SimJson : JsonSerializerContext;

/// <summary>
/// Thinks and acts in a loop until it has taken its steps. Each scripted answer picks the next node, so a retry
/// can take another route than the attempt it replaces.
/// </summary>
[Agent("sim-loop")]
internal sealed partial class LoopAgent(ScriptedCalls calls, RunLedger ledger)
{
    [AgentNode(Start = true)]
    public async Task<NodeResult<LoopState>> Think(LoopState state, AgentContext context)
    {
        ledger.Ran(context, SimJson.Default.LoopState, state);
        var answer = await calls.CallAsync(context, "model");
        var next = state with { Trail = [.. state.Trail, answer] };
        return state.Step >= state.Steps ? Complete(next)
            : answer % 3 == 0 ? Next.Think(next with { Step = state.Step + 1 })
            : Next.Act(next);
    }

    [AgentNode]
    public async Task<NodeResult<LoopState>> Act(LoopState state, AgentContext context)
    {
        ledger.Ran(context, SimJson.Default.LoopState, state);
        var result = await calls.CallAsync(context, "tool");
        return Next.Think(state with { Step = state.Step + 1, Trail = [.. state.Trail, result] });
    }
}

/// <summary>
/// The thinking of <see cref="LoopAgent"/> as a graph step: one scripted answer, appended to the trail. The graph's
/// branch reads that answer from the committed state, so a retry can take another route than the attempt it replaces.
/// </summary>
internal sealed class ThinkNode(ScriptedCalls calls, RunLedger ledger) : IAgentStep<LoopState>
{
    public async ValueTask<LoopState> RunAsync(LoopState state, AgentContext context)
    {
        ledger.Ran(context, SimJson.Default.LoopState, state);
        var answer = await calls.CallAsync(context, "model");
        return state with { Step = state.Step + 1, Trail = [.. state.Trail, answer] };
    }
}

internal sealed class ActNode(ScriptedCalls calls, RunLedger ledger) : IAgentStep<LoopState>
{
    public async ValueTask<LoopState> RunAsync(LoopState state, AgentContext context)
    {
        ledger.Ran(context, SimJson.Default.LoopState, state);
        var result = await calls.CallAsync(context, "tool");
        return state with { Step = state.Step + 1, Trail = [.. state.Trail, result] };
    }
}

internal sealed class ReportNode(RunLedger ledger) : IAgentStep<LoopState>
{
    public ValueTask<LoopState> RunAsync(LoopState state, AgentContext context)
    {
        ledger.Ran(context, SimJson.Default.LoopState, state);
        return ValueTask.FromResult(state);
    }
}

/// <summary><see cref="LoopAgent"/>'s think, act, and report as an agent graph.</summary>
internal sealed class GraphAgent : IAgent<LoopState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<LoopState>
        .Create("sim-graph")
        .Then<ThinkNode>()
        .Branch(branch => branch
            .When(s => s.Trail[^1] % 3 == 0)
                .Then<ActNode>()
                .Then<ActNode>(name: "act-again")
            .When(s => s.Trail[^1] % 3 == 1)
                .Complete())
        .Then<ReportNode>()
        .Build();
}

/// <summary>
/// Thinks, and acts when the answer is a multiple of 3, in a loop that ends when an answer leaves 1 over 3, or after
/// three passes, ten seconds apart. Then it reports.
/// </summary>
internal sealed class LoopGraphAgent : IAgent<LoopState>
{
    public const int Passes = 3;

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    public static AgentDefinition Definition { get; } = AgentGraph<LoopState>
        .Create("sim-loop-graph")
        .Repeat(loop => loop
            .Then<ThinkNode>()
            .Branch(branch => branch
                .When(s => s.Trail[^1] % 3 == 0)
                    .Then<ActNode>())
            .Until(s => s.Trail[^1] % 3 == 1)
            .MaxIterations(Passes)
            .Every(Interval))
        .Then<ReportNode>()
        .Build();
}

/// <summary>
/// Searches in parallel branches, one fewer when the planner's answer is odd, joins what each branch found, waits
/// thirty seconds, and reports. A branch whose tool answers 4 or 9 fails.
/// </summary>
[Agent("sim-fan")]
internal sealed partial class FanAgent(ScriptedCalls calls, RunLedger ledger)
{
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);

    private static readonly string[] Branches = [.. Enumerable.Range(0, NodeResult<FanState>.FanOut.MaxBranches).Select(i => ((char)('a' + i)).ToString())];

    [AgentNode(Start = true)]
    public async Task<NodeResult<FanState>> Plan(FanState state, AgentContext context)
    {
        ledger.Ran(context, SimJson.Default.FanState, state);
        var width = await calls.CallAsync(context, "model") % 2 == 0 ? state.Width : Math.Max(1, state.Width - 1);
        return FanOut(Next.Join(state), [.. Branches.Take(width).Select(name => (name, Next.Search(state with { Branch = name })))]);
    }

    [AgentNode]
    public async Task<NodeResult<FanState>> Search(FanState state, AgentContext context)
    {
        ledger.Ran(context, SimJson.Default.FanState, state);
        var found = await calls.CallAsync(context, "tool");
        return found % 5 == 4 ? Fail($"branch {state.Branch} found nothing") : Complete(state with { Found = found });
    }

    [AgentNode]
    public NodeResult<FanState> Join(FanState state, AgentContext context)
    {
        var branches = context.Branches<FanState>()!;
        ledger.Joined(context, SimJson.Default.FanState, state, branches);
        var joined = branches.OrderBy(b => b.Key, StringComparer.Ordinal).Select(b => b.Value switch
        {
            BranchOutcome<FanState>.Completed completed => $"{b.Key}={completed.State.Found}",
            BranchOutcome<FanState>.Failed => $"{b.Key} failed",
            _ => $"{b.Key} skipped",
        });
        return Delay(Pause, Next.Report(state with { Joined = [.. joined] }));
    }

    [AgentNode]
    public NodeResult<FanState> Report(FanState state, AgentContext context)
    {
        ledger.Ran(context, SimJson.Default.FanState, state);
        return Complete(state);
    }
}

/// <summary>
/// Waits for answers, one signal at a time, until it has the number it wants. With a patience, a wait that runs
/// out completes the run with what it has.
/// </summary>
[Agent("sim-collect")]
internal sealed partial class CollectAgent(RunLedger ledger)
{
    [AgentNode(Start = true)]
    public NodeResult<CollectState> Collect(CollectState state, AgentContext context)
    {
        var answer = context.Signal<Answer>();
        ledger.Ran(context, SimJson.Default.CollectState, state, answer?.Token);
        if (context.TimedOut)
        {
            return Complete(state with { TimedOut = true });
        }
        var next = answer is null ? state : state with { Tokens = [.. state.Tokens, answer.Token] };
        return next.Tokens.Count >= next.Wanted
            ? Complete(next)
            : Suspend.For<Answer>(next, next.PatienceSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);
    }
}

/// <summary>Awaits a task the harness does not own, so its handler is neither done nor parked on the harness.</summary>
[Agent("sim-foreign-await")]
internal sealed partial class ForeignAwaitAgent(RunLedger ledger)
{
    private static readonly TaskCompletionSource Never = new();

    [AgentNode(Start = true)]
    public async Task<NodeResult<RogueState>> Wait(RogueState state, AgentContext context)
    {
        ledger.Ran(context, SimJson.Default.RogueState, state);
        await Never.Task;
        return Complete(state);
    }
}

/// <summary>Writes a fresh random id into its state, so two runs of the same plan differ.</summary>
[Agent("sim-random-state")]
internal sealed partial class RandomStateAgent(RunLedger ledger)
{
    [AgentNode(Start = true)]
    public NodeResult<RogueState> Roll(RogueState state, AgentContext context)
    {
        ledger.Ran(context, SimJson.Default.RogueState, state);
        return Complete(new RogueState(Guid.NewGuid().ToString("N")));
    }
}
