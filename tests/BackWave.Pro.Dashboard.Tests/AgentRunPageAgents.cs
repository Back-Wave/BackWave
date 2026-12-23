using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.Pro.Dashboard.Tests;

public sealed record PageState(string Subject, string? Branch, IReadOnlyList<string> Found, string? Note);

[Agent("page-fan")]
public sealed partial class PageFanAgent
{
    public const string FirstFailure = "the right source did not answer in time";

    [AgentNode(Start = true)]
    public NodeResult<PageState> Plan(PageState state)
        => FanOut(Next.Merge(state), ("left", Next.Look(state with { Branch = "left" })), ("right", Next.Look(state with { Branch = "right" })));

    [AgentNode]
    public NodeResult<PageState> Look(PageState state, AgentContext context)
    {
        if (state.Branch == "right" && context.Attempt == 1)
        {
            throw new TimeoutException(FirstFailure);
        }
        return Complete(state with { Found = [$"{state.Branch} found {state.Subject}"] });
    }

    [AgentNode]
    public NodeResult<PageState> Merge(PageState state, AgentContext context)
        => Complete(state with
        {
            Found = [.. context.Branches<PageState>()!.Values.OfType<BranchOutcome<PageState>.Completed>().SelectMany(b => b.State.Found)],
        });
}

[AgentSignal("go")]
public sealed partial record Go(string By);

[Agent("page-wait")]
public sealed partial class PageWaitAgent
{
    [AgentNode(Start = true)]
    public NodeResult<PageState> Ask(PageState state, AgentContext context)
        => context.Signal<Go>() is { } go ? Complete(state with { Note = $"{go.By} said go" }) : Suspend.For<Go>(state, TimeSpan.FromDays(1));
}

[Effect("page.refund", Requires = ["page.refund"])]
public sealed partial record PageRefund(string OrderId, decimal Amount) : IEffect<PageReceipt>;

public sealed record PageReceipt(string RefundId);

[Agent("page-refund", Requires = ["page.refund"])]
public sealed partial class PageRefundAgent
{
    public const string Unit = "usd-cents";
    public const long Budget = 50_000;

    [AgentNode(Start = true)]
    public NodeResult<PageState> Propose(PageState state) => Effect(state, new PageRefund("ORD-480", 480m), then: Next.Record);

    [AgentNode]
    public NodeResult<PageState> Record(PageState state, AgentContext context)
        => Complete(state with { Note = context.Outcome<PageReceipt>() is EffectOutcome<PageReceipt>.Succeeded ? "refunded" : "not refunded" });
}

public sealed class PageRefundHandler : IEffectHandler<PageRefund, PageReceipt>
{
    public ValueTask<PageReceipt> DispatchAsync(PageRefund effect, EffectContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(new PageReceipt("rf_0001"));
}

[Agent("page-fail")]
public sealed partial class PageFailAgent
{
    public const string Reason = "the order was not found";

    [AgentNode(Start = true)]
    public NodeResult<PageState> Check(PageState state) => Fail(Reason);
}

[Agent("page-skip")]
public sealed partial class PageSkipAgent
{
    [AgentNode(Start = true)]
    public NodeResult<PageState> Triage(PageState state) => state.Note == "escalate" ? Next.Escalate(state) : Complete(state);

    [AgentNode]
    public NodeResult<PageState> Escalate(PageState state) => Complete(state);
}

[Agent("page-join-fail")]
public sealed partial class PageJoinFailAgent
{
    public const string Reason = "a branch found nothing";

    [AgentNode(Start = true)]
    public NodeResult<PageState> Split(PageState state)
        => FanOut(Next.Gather(state), ("good", Next.Find(state with { Branch = "good" })), ("dead", Next.Find(state with { Branch = "dead" })));

    [AgentNode]
    public NodeResult<PageState> Find(PageState state)
        => state.Branch == "dead" ? throw new InvalidOperationException("the source is down") : Complete(state);

    [AgentNode]
    public NodeResult<PageState> Gather(PageState state, AgentContext context)
        => context.Branches<PageState>()!.Values.Any(b => b is BranchOutcome<PageState>.Failed) ? Fail(Reason) : Complete(state);
}

[Agent("page-branch-fail")]
public sealed partial class PageBranchFailAgent
{
    [AgentNode(Start = true)]
    public NodeResult<PageState> Split(PageState state)
        => FanOut(Next.Gather(state), ("good", Next.Find(state with { Branch = "good" })), ("dead", Next.Find(state with { Branch = "dead" })));

    [AgentNode]
    public NodeResult<PageState> Find(PageState state) => state.Branch == "dead" ? Fail("the source found nothing") : Complete(state);

    [AgentNode]
    public NodeResult<PageState> Gather(PageState state) => Next.Ship(state);

    [AgentNode]
    public NodeResult<PageState> Ship(PageState state) => throw new InvalidOperationException("the carrier is down");
}

[Agent("page-limit")]
public sealed partial class PageLimitAgent
{
    public const int MaxNodeExecutions = 4;

    private static readonly ConcurrentDictionary<Guid, bool> Failed = new();

    [AgentNode(Start = true)]
    public NodeResult<PageState> Flaky(PageState state, AgentContext context)
        => Failed.TryAdd(context.RunId, true) ? throw new InvalidOperationException("the first try fails") : Next.Spin(state);

    [AgentNode]
    public NodeResult<PageState> Spin(PageState state) => Next.Spin(state);
}

[Agent("page-parent")]
public sealed partial class PageParentAgent
{
    [AgentNode(Start = true)]
    public NodeResult<PageState> Spawn(PageState state)
        => StartChild<PageWaitAgent, PageState>(state, state, then: Next.Done, ScopeAttributes.From([new("region", "eu")]));

    [AgentNode]
    public NodeResult<PageState> Done(PageState state) => Complete(state);
}

[Agent("page-tree")]
public sealed partial class PageTreeAgent
{
    [AgentNode(Start = true)]
    public NodeResult<PageState> Root(PageState state) => StartChild<PageParentAgent, PageState>(state, state, then: Next.Done);

    [AgentNode]
    public NodeResult<PageState> Done(PageState state) => Complete(state);
}

[Agent("page-brood")]
public sealed partial class PageBroodAgent
{
    public const int Children = 51;

    [AgentNode(Start = true)]
    public NodeResult<PageState> Hatch(PageState state)
        => state.Found.Count == Children
            ? Complete(state)
            : StartChild<PageSkipAgent, PageState>(state with { Found = [.. state.Found, $"child {state.Found.Count + 1}"] }, state, then: Next.Hatch);
}

[Agent("page-roll")]
public sealed partial class PageRollAgent
{
    public const int NodesPerSegment = 2;

    [AgentNode(Start = true)]
    public NodeResult<PageState> Tick(PageState state)
        => state.Found.Count == 4 ? Complete(state) : Next.Tick(state with { Found = [.. state.Found, $"tick {state.Found.Count + 1}"] });
}

[Agent("page-lane-wait")]
public sealed partial class PageLaneWaitAgent
{
    [AgentNode(Start = true)]
    public NodeResult<PageState> Plan(PageState state)
        => FanOut(Next.Merge(state), ("nap", Next.Nap(state with { Branch = "nap" })), ("ask", Next.Ask(state with { Branch = "ask" })));

    [AgentNode]
    public NodeResult<PageState> Nap(PageState state)
        => state.Note is null ? Delay(TimeSpan.FromDays(1), Next.Nap(state with { Note = "rested" })) : Complete(state);

    [AgentNode]
    public NodeResult<PageState> Ask(PageState state, AgentContext context)
        => context.Signal<Go>() is { } go ? Complete(state with { Note = $"{go.By} said go" }) : Suspend.For<Go>(state, TimeSpan.FromDays(1));

    [AgentNode]
    public NodeResult<PageState> Merge(PageState state) => Complete(state);
}

[Agent("page-slow")]
public sealed partial class PageSlowAgent
{
    [AgentNode(Start = true)]
    public async Task<NodeResult<PageState>> Work(PageState state, AgentContext context)
    {
        await Task.Delay(Timeout.Infinite, context.CancellationToken);
        return Complete(state);
    }
}

[Effect("page.charge", Requires = ["page.charge"])]
public sealed partial record PageCharge(long Cents) : IEffect<PageReceipt>;

public sealed class PageChargeHandler : IEffectHandler<PageCharge, PageReceipt>
{
    public ValueTask<PageReceipt> DispatchAsync(PageCharge effect, EffectContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(new PageReceipt("ch_0001"));
}

[Agent("page-spend", Requires = ["page.charge"])]
public sealed partial class PageSpendAgent
{
    public const long Budget = 50_000;
    public const long Spent = 46_000;

    [AgentNode(Start = true)]
    public NodeResult<PageState> Charge(PageState state) => Effect(state, new PageCharge(Spent), then: Next.Work);

    [AgentNode]
    public async Task<NodeResult<PageState>> Work(PageState state, AgentContext context)
    {
        await Task.Delay(Timeout.Infinite, context.CancellationToken);
        return Complete(state);
    }
}

[Agent("page-later")]
public sealed partial class PageLaterAgent
{
    [AgentNode(Start = true)]
    public NodeResult<PageState> Plan(PageState state) => Delay(TimeSpan.FromDays(1), Next.Send(state));

    [AgentNode]
    public NodeResult<PageState> Send(PageState state) => Complete(state);
}

[Agent("page-stubborn")]
public sealed partial class PageStubbornAgent
{
    public static readonly ConcurrentDictionary<Guid, TaskCompletionSource> Entered = new();

    public static readonly ConcurrentDictionary<Guid, TaskCompletionSource> Stopped = new();

    public static readonly ConcurrentDictionary<Guid, TaskCompletionSource> Gates = new();

    public static TaskCompletionSource Of(ConcurrentDictionary<Guid, TaskCompletionSource> signals, Guid runId)
        => signals.GetOrAdd(runId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    [AgentNode(Start = true)]
    public async Task<NodeResult<PageState>> Work(PageState state, AgentContext context)
    {
        Of(Entered, context.RunId).TrySetResult();
        using var stop = context.CancellationToken.Register(() => Of(Stopped, context.RunId).TrySetResult());
        await Of(Gates, context.RunId).Task;
        return Next.Done(state with { Note = "worked" });
    }

    [AgentNode]
    public NodeResult<PageState> Done(PageState state) => Complete(state);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(PageState))]
[JsonSerializable(typeof(Go))]
[JsonSerializable(typeof(PageRefund))]
[JsonSerializable(typeof(PageReceipt))]
[JsonSerializable(typeof(PageCharge))]
internal sealed partial class PageJson : JsonSerializerContext;
