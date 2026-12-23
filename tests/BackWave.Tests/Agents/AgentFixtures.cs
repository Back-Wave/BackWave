using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

public sealed record ResearchState(string Objective, int Round, List<string> Notes);

public sealed record RouteState(string Path);

public sealed record BigState(string Text);

public sealed record SurveyState(string Source, List<string> Found);

public sealed record ApprovalState(string Request, string? Outcome);

public sealed record TickState(int Ticks, int Limit);

public sealed record CollectState(List<string> Answers, int Wanted);

[AgentSignal("approve")]
public sealed partial record Approve(bool Approved, string By);

[AgentSignal("unlisted")]
public sealed partial record Unlisted(string Text);

/// <summary>
/// A hand-written signal that takes the wait key of an approval, which the generator never emits. Set
/// <see cref="Key"/> to the approval's wait key; only one test does.
/// </summary>
public sealed record ForgedApproval(
    [property: JsonPropertyName("approved")] bool Approved,
    [property: JsonPropertyName("approver")] string Approver,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("approverChecked")] bool ApproverChecked) : IAgentSignal
{
    public static string Key { get; set; } = "approval:";

    public static string SignalName => Key;
}

/// <summary>A hand-written signal under a fixed name with the reserved approval prefix, which the generator never emits.</summary>
public sealed record ReservedApproval(bool Approved) : IAgentSignal
{
    public static string SignalName => "approval:" + new string('a', 64);
}

/// <summary>
/// A hand-written signal whose name is harmless on its first read and an approval's wait key after it. Only one
/// test sends it.
/// </summary>
public sealed record ShapeShifter(int Value) : IAgentSignal
{
    public const string FirstName = "shape-shifter";

    public static int Reads;

    public static string SignalName => Interlocked.Increment(ref Reads) == 1 ? FirstName : "approval:" + new string('b', 64);
}

/// <summary>A hand-written signal that takes the wait key of a child run's end, which the generator never emits.</summary>
public sealed record ForgedChildEnd(string Status) : IAgentSignal
{
    public static string SignalName => "child:0193a1b2-0000-7000-8000-0000000000cc";
}

[JsonSerializable(typeof(ResearchState))]
[JsonSerializable(typeof(RouteState))]
[JsonSerializable(typeof(LoopState))]
[JsonSerializable(typeof(BigState))]
[JsonSerializable(typeof(SurveyState))]
[JsonSerializable(typeof(ApprovalState))]
[JsonSerializable(typeof(Approve))]
[JsonSerializable(typeof(TickState))]
[JsonSerializable(typeof(CollectState))]
[JsonSerializable(typeof(RefundState))]
[JsonSerializable(typeof(IssueRefund))]
[JsonSerializable(typeof(RefundReceipt))]
[JsonSerializable(typeof(SendMail))]
[JsonSerializable(typeof(MailReceipt))]
[JsonSerializable(typeof(IssueRefunds))]
[JsonSerializable(typeof(RerunState))]
[JsonSerializable(typeof(ForgedApproval))]
[JsonSerializable(typeof(ForgedChildEnd))]
[JsonSerializable(typeof(ShapeShifter))]
[JsonSerializable(typeof(ShiftState))]
public partial class AgentTestJson : JsonSerializerContext;

/// <summary>Names properties in camel case and lists signals of its own, so a signal it writes reads wrong elsewhere.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RouteState))]
[JsonSerializable(typeof(Approve))]
[JsonSerializable(typeof(Unlisted))]
public partial class CamelTestJson : JsonSerializerContext;

/// <summary>Counts node executions per attempt so a test can see what ran.</summary>
public sealed class NodeLog
{
    private readonly List<(string Node, int Attempt)> _runs = [];

    public IReadOnlyList<(string Node, int Attempt)> Runs
    {
        get
        {
            lock (_runs)
            {
                return [.. _runs];
            }
        }
    }

    private readonly List<string> _notes = [];

    public IReadOnlyList<string> Notes
    {
        get
        {
            lock (_runs)
            {
                return [.. _notes];
            }
        }
    }

    public void Ran(AgentContext context)
    {
        lock (_runs)
        {
            _runs.Add((context.Node, context.Attempt));
        }
    }

    public void Note(string note)
    {
        lock (_runs)
        {
            _notes.Add(note);
        }
    }
}

/// <summary>Plans, then researches and evaluates until three rounds are done.</summary>
[Agent("research", Version = 2)]
public partial class ResearchAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<ResearchState> Plan(ResearchState state, AgentContext context)
    {
        log.Ran(context);
        return Next.Research(state with { Notes = [.. state.Notes, "plan"] });
    }

    [AgentNode]
    public Task<NodeResult<ResearchState>> Research(ResearchState state, AgentContext context)
    {
        log.Ran(context);
        var round = state.Round + 1;
        return Task.FromResult(Next.Evaluate(state with { Round = round, Notes = [.. state.Notes, $"research {round} attempt {context.Attempt}"] }));
    }

    [AgentNode]
    public ValueTask<NodeResult<ResearchState>> Evaluate(ResearchState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.Round < 3 ? Next.Research(state) : Complete(state with { Notes = [.. state.Notes, "done"] }));
    }
}

/// <summary>Takes route A on its first attempt and route B on every later one.</summary>
[Agent("route")]
public partial class RouteAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<RouteState> Decide(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return context.Attempt == 1 ? Next.A(state) : Next.B(state);
    }

    [AgentNode]
    public NodeResult<RouteState> A(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(new RouteState("A"));
    }

    [AgentNode]
    public NodeResult<RouteState> B(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(new RouteState("B"));
    }
}

/// <summary>Appends one character to a large state and completes.</summary>
[Agent("big")]
public partial class BigAgent
{
    [AgentNode(Start = true)]
    public NodeResult<BigState> Grow(BigState state) => Complete(new BigState(state.Text + "!"));
}

public sealed class NodeLatch
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

[Agent("latched")]
public partial class LatchedAgent(NodeLatch latch)
{
    [AgentNode(Start = true)]
    public async Task<NodeResult<RouteState>> Work(RouteState state, AgentContext context)
    {
        latch.Entered.TrySetResult();
        await latch.Release.Task.WaitAsync(context.CancellationToken);
        return Complete(state);
    }
}

/// <summary>Fails the run with a reason.</summary>
[Agent("refuse")]
public partial class RefuseAgent
{
    [AgentNode(Start = true)]
    public NodeResult<RouteState> Check(RouteState state) => Fail($"refused {state.Path}");
}

/// <summary>Continues on its first attempt. A retry does what the state's path names: complete, fail, or throw.</summary>
[Agent("flip")]
public partial class FlipAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<RouteState> Decide(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return (context.Attempt, state.Path) switch
        {
            (1, _) => Next.After(state),
            (_, "complete") => Complete(new RouteState("completed on retry")),
            (_, "fail") => Fail("failed on retry"),
            _ => throw new InvalidOperationException("the retry throws"),
        };
    }

    [AgentNode]
    public NodeResult<RouteState> After(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(new RouteState("after"));
    }
}

/// <summary>Fans out one branch more than a fan-out allows.</summary>
[Agent("too-wide")]
public partial class TooWideAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<RouteState> Spread(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return FanOut(Next.Leaf(state), [.. Enumerable.Range(0, NodeResult<RouteState>.FanOut.MaxBranches + 1).Select(i => ($"b{i}", Next.Leaf(state)))]);
    }

    [AgentNode]
    public NodeResult<RouteState> Leaf(RouteState state) => Complete(state);
}

/// <summary>Fans out to a branch that starts with no node: a null start, or a completion, as the state's path names.</summary>
[Agent("misrouted-fan-out")]
public partial class MisroutedFanOutAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<RouteState> Spread(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return state.Path == "null"
            ? new NodeResult<RouteState>.FanOut([("a", null!)], (NodeResult<RouteState>.Continue)Next.Leaf(state))
            : FanOut(Next.Leaf(state), ("a", Complete(state)));
    }

    [AgentNode]
    public NodeResult<RouteState> Leaf(RouteState state) => Complete(state);
}

/// <summary>Returns the invalid result the state's path names, or throws the node's own ArgumentException for "own".</summary>
[Agent("invalid-result")]
public partial class InvalidResultAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<RouteState> Decide(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return state.Path switch
        {
            "delay-to-complete" => Delay(TimeSpan.FromMinutes(1), Complete(state)),
            "delay-until-to-fail" => Delay(DateTimeOffset.UnixEpoch, Fail("no")),
            "join-at-complete" => FanOut(Complete(state), ("a", Next.Leaf(state))),
            "fan-out-of-null" => FanOut(Next.Leaf(state), null!),
            "negative-delay" => Delay(TimeSpan.FromSeconds(-1), Next.Leaf(state)),
            "negative-timeout" => Suspend.For<Approve>(state, TimeSpan.FromSeconds(-1)),
            "approval-signal" => Suspend.For<ReservedApproval>(state),
            "child-signal" => Suspend.For<ForgedChildEnd>(state),
            "null" => null!,
            "nowhere" => new NodeResult<RouteState>.Continue("Nowhere", state),
            _ => throw new ArgumentException("the input is bad", nameof(state)),
        };
    }

    [AgentNode]
    public NodeResult<RouteState> Leaf(RouteState state) => Complete(state);
}

/// <summary>Searches three sources in parallel, one of which always throws, and merges what each branch reports.</summary>
[Agent("survey")]
public partial class SurveyAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<SurveyState> Plan(SurveyState state) => FanOut(
        Next.Merge(state),
        ("web", Next.Search(state with { Source = "web" })),
        ("docs", Next.Search(state with { Source = "docs" })),
        ("broken", Next.Explode(state)));

    [AgentNode]
    public NodeResult<SurveyState> Search(SurveyState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state with { Found = [$"{state.Source} result"] });
    }

    [AgentNode]
    public NodeResult<SurveyState> Explode(SurveyState state, AgentContext context)
    {
        log.Ran(context);
        throw new InvalidOperationException("the search engine is down");
    }

    [AgentNode]
    public NodeResult<SurveyState> Merge(SurveyState state, AgentContext context)
    {
        log.Ran(context);
        var outcomes = context.Branches<SurveyState>()!.OrderBy(b => b.Key, StringComparer.Ordinal).Select(b => b.Value switch
        {
            BranchOutcome<SurveyState>.Completed c => $"{b.Key}: completed with {string.Join(", ", c.State.Found)}",
            BranchOutcome<SurveyState>.Failed f => $"{b.Key}: failed ({f.Reason})",
            BranchOutcome<SurveyState>.Skipped => $"{b.Key}: skipped",
            _ => throw new InvalidOperationException(),
        });
        return Next.Report(state with { Found = [.. outcomes] });
    }

    [AgentNode]
    public NodeResult<SurveyState> Report(SurveyState state) => Complete(state);
}

/// <summary>Searches as many sources in parallel as a fan-out allows, and joins what each branch found.</summary>
[Agent("wide-survey")]
public partial class WideSurveyAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<SurveyState> Plan(SurveyState state) => FanOut(
        Next.Merge(state),
        [.. Enumerable.Range(0, NodeResult<SurveyState>.FanOut.MaxBranches).Select(i => ($"b{i:D2}", Next.Search(state with { Source = $"b{i:D2}" })))]);

    [AgentNode]
    public NodeResult<SurveyState> Search(SurveyState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state with { Found = [state.Source] });
    }

    [AgentNode]
    public NodeResult<SurveyState> Merge(SurveyState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state with
        {
            Found = [.. context.Branches<SurveyState>()!.OrderBy(b => b.Key, StringComparer.Ordinal)
                .Select(b => b.Value is BranchOutcome<SurveyState>.Completed c ? string.Join(", ", c.State.Found) : $"{b.Key}: not completed")],
        });
    }
}

/// <summary>Fans out to a branch whose node continues instead of ending its branch.</summary>
[Agent("wandering-survey")]
public partial class WanderingSurveyAgent
{
    [AgentNode(Start = true)]
    public NodeResult<SurveyState> Plan(SurveyState state) => FanOut(Next.Merge(state), ("lost", Next.Wander(state)));

    [AgentNode]
    public NodeResult<SurveyState> Wander(SurveyState state) => Next.Merge(state);

    [AgentNode]
    public NodeResult<SurveyState> Merge(SurveyState state, AgentContext context)
        => Complete(state with { Found = [.. context.Branches<SurveyState>()!.Select(b => b.Value is BranchOutcome<SurveyState>.Failed f ? f.Reason : "not failed")] });
}

/// <summary>Waits thirty days, then wakes and completes.</summary>
[Agent("sleeper")]
public partial class SleeperAgent(NodeLog log)
{
    public static readonly TimeSpan Nap = TimeSpan.FromDays(30);

    [AgentNode(Start = true)]
    public NodeResult<RouteState> Sleep(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return Delay(Nap, Next.Wake(state with { Path = "slept" }));
    }

    [AgentNode]
    public NodeResult<RouteState> Wake(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state with { Path = state.Path + " and woke" });
    }
}

/// <summary>Fans out or delays on its first attempt, as the state's path names, and completes on a retry.</summary>
[Agent("second-thoughts")]
public partial class SecondThoughtsAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<RouteState> Decide(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return (context.Attempt, state.Path) switch
        {
            (1, "fan-out") => FanOut(Next.After(state), ("only", Next.After(state))),
            (1, _) => Delay(TimeSpan.FromMinutes(5), Next.After(state)),
            _ => Complete(new RouteState("completed on retry")),
        };
    }

    [AgentNode]
    public NodeResult<RouteState> After(RouteState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(new RouteState("after"));
    }
}

/// <summary>Works for ten minutes of the clock, then delays the run for an hour. Its first wake fails.</summary>
[Agent("slow-sleeper")]
public partial class SlowSleeperAgent(ManualClock clock)
{
    public static readonly TimeSpan Work = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan Nap = TimeSpan.FromHours(1);

    [AgentNode(Start = true)]
    public NodeResult<RouteState> Sleep(RouteState state)
    {
        clock.Advance(Work);
        return Delay(Nap, Next.Wake(state));
    }

    [AgentNode]
    public NodeResult<RouteState> Wake(RouteState state, AgentContext context)
        => context.Attempt == 1 ? throw new InvalidOperationException("the first wake fails") : Complete(state);
}

/// <summary>
/// Asks for approval and waits two days for it, or until it comes when the request is "forever". Ends with
/// who answered, or with the timeout. A "flaky" request throws the first time it times out.
/// </summary>
[Agent("approver")]
public partial class ApproverAgent(NodeLog log)
{
    public static readonly TimeSpan Patience = TimeSpan.FromDays(2);

    [AgentNode(Start = true)]
    public NodeResult<ApprovalState> Ask(ApprovalState state, AgentContext context)
    {
        log.Ran(context);
        if (context.TimedOut)
        {
            if (state.Request == "flaky" && !log.Notes.Contains("flaked"))
            {
                log.Note("flaked");
                throw new TimeoutException("the approval service did not answer");
            }
            log.Note("timed out");
            return Complete(state with { Outcome = "timed out" });
        }
        if (context.Signal<Approve>() is { } answer)
        {
            var outcome = $"{(answer.Approved ? "approved" : "denied")} by {answer.By}";
            log.Note(outcome);
            return Complete(state with { Outcome = outcome });
        }
        return Suspend.For<Approve>(state, state.Request == "forever" ? null : Patience);
    }
}

/// <summary>Ticks once a second until its limit, noting each tick and any capability the controls took away.</summary>
[Agent("ticker")]
public partial class TickerAgent(NodeLog log)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    [AgentNode(Start = true)]
    public NodeResult<TickState> Tick(TickState state, AgentContext context)
    {
        log.Note(context.Revoked.Count == 0 ? $"tick {state.Ticks}" : $"tick {state.Ticks} without {string.Join(",", context.Revoked)}");
        return state.Ticks < state.Limit ? Delay(Interval, Next.Tick(state with { Ticks = state.Ticks + 1 })) : Complete(state);
    }
}

/// <summary>Completes at once. Its serializer is <see cref="CamelTestJson"/>.</summary>
[Agent("camel")]
public partial class CamelAgent
{
    [AgentNode(Start = true)]
    public NodeResult<RouteState> Start(RouteState state) => Complete(state);
}

/// <summary>Waits for one answer after another, noting who sent each, until it has the number it wants.</summary>
[Agent("collector")]
public partial class CollectorAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<CollectState> Collect(CollectState state, AgentContext context)
    {
        log.Ran(context);
        if (context.Signal<Approve>() is { } answer)
        {
            log.Note(answer.By);
            state = state with { Answers = [.. state.Answers, answer.By] };
        }
        return state.Answers.Count < state.Wanted ? Suspend.For<Approve>(state, null) : Complete(state);
    }
}
