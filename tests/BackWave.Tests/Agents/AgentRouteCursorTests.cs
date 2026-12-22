using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents;

/// <summary>
/// The cursor a route commits: <see cref="LoopAgent"/> counts its passes only in the cursor, never in its state, so a
/// run that ends after exactly <see cref="LoopAgent.Passes"/> passes read each pass back from the route that carried it.
/// </summary>
public sealed class AgentRouteCursorTests
{
    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static AgentTestHost Host(bool rollOver, int maxAttempts = 3, Action<GovernanceBuilder>? governance = null) => new(
        maxAttempts: maxAttempts,
        gates: AgentTestHost.AllowEverything,
        governance: governance,
        agentOptions: (type, options) =>
        {
            if (type == typeof(LoopAgent))
            {
                options.Limits(limits =>
                {
                    limits.MaxNodeExecutions = 30;
                    limits.NodesPerSegment = rollOver ? 1 : limits.NodesPerSegment;
                });
            }
        });

    private static async Task<IReadOnlyList<Guid>> SegmentsOfAsync(AgentTestHost host, Guid runId)
        => await ((IRunIndexStore)host.Harness.Store).FindRunsAsync(RunAttribute.RunKey, runId.ToString("D"), null, 100);

    public static TheoryData<Carrier, bool> Carriers()
    {
        var data = new TheoryData<Carrier, bool>();
        foreach (var carrier in Enum.GetValues<Carrier>())
        {
            data.Add(carrier, false);
            data.Add(carrier, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Carriers))]
    public async Task ALoopThatCountsItsPassesInTheCursor_EndsAfterExactlyItsPasses_ThroughEachCarrier(Carrier carrier, bool rollOver)
    {
        var host = Host(
            rollOver,
            maxAttempts: carrier == Carrier.Rerun ? 1 : 3,
            governance: carrier == Carrier.Approval
                ? g => g.Effect<IssueRefund, RefundReceipt, RefundHandler>()
                    .Policy<IssueRefund>("refund-approval", r => r.Approver is null ? PolicyDecision.RequireApproval("every refund needs an approval") : PolicyDecision.Allow)
                : null);
        var runId = await host.Agents.StartAsync<LoopAgent, LoopState>(new LoopState(carrier));

        await DriveAsync(host, runId, carrier);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.True(run.Status == AgentRunStatus.Completed, $"The run is {run.Status}: {run.FailureReason}. Notes: {string.Join("; ", host.Log.Notes)}");
        Assert.Equal(Expected(carrier), host.Log.Notes);
        Assert.Equal("Done", run.History[^1].Node);
        Assert.All(run.History, h => Assert.Contains(h.Node, LoopAgent.NodeNames));
        Assert.Equal(rollOver, (await SegmentsOfAsync(host, runId)).Count > 1);
    }

    private static IReadOnlyList<string> Expected(Carrier carrier)
    {
        var passes = Enumerable.Range(0, LoopAgent.Passes + 1);
        IEnumerable<string> notes = carrier switch
        {
            Carrier.Continue or Carrier.Delay or Carrier.Hold => passes.Select(p => $"Body {p}"),
            Carrier.Suspend => passes.SelectMany(p => p < LoopAgent.Passes ? new[] { $"Body {p}", $"Body {p} woken" } : new[] { $"Body {p}" }),
            Carrier.Effect or Carrier.Approval => passes.Select(p => p == 0 ? "Body 0" : $"Body {p} after effect"),
            Carrier.Child => passes.Select(p => p == 0 ? "Body 0" : $"Body {p} after child"),
            Carrier.FanOut => passes.SelectMany(p => p == 0 ? new[] { "Body 0" } : new[] { "Leaf ", $"Body {p} join" }),
            Carrier.Rerun => ["Body 0", "Body 1", "Body 2 failed", "Body 2", "Body 3"],
            _ => throw new ArgumentOutOfRangeException(nameof(carrier)),
        };
        return [.. notes, "Done "];
    }

    private static async Task DriveAsync(AgentTestHost host, Guid runId, Carrier carrier)
    {
        switch (carrier)
        {
            case Carrier.Suspend:
                for (var pass = 0; pass < LoopAgent.Passes; pass++)
                {
                    await host.DrainAsync();
                    Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "bob"), $"approve-{pass}"));
                }
                break;
            case Carrier.Approval:
                for (var pass = 0; pass < LoopAgent.Passes; pass++)
                {
                    await host.DrainAsync();
                    var approval = (await host.Agents.GetRunAsync(runId))!.Wait?.Approval;
                    Assert.NotNull(approval);
                    Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
                }
                break;
            case Carrier.Hold:
                await host.Harness.RunDueAsync();
                var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
                await host.DrainAsync();
                Assert.Equal(AgentWaitReason.Paused, (await host.Agents.GetRunAsync(runId))!.Wait?.Reason);
                Assert.Equal(ControlLiftResult.Lifted, await host.Operator.LiftControlAsync(disable.ControlId, "bob"));
                break;
            case Carrier.Rerun:
                await host.DrainAsync();
                Assert.Equal(AgentRunStatus.Failed, (await host.Agents.GetRunAsync(runId))!.Status);
                var members = new List<JobRecord>();
                foreach (var segment in await SegmentsOfAsync(host, runId))
                {
                    members.AddRange((await host.Harness.Store.GetWorkflowAsync(segment))!.Members);
                }
                var failed = Assert.Single(members, m => m.State == JobState.DeadLettered);
                Assert.Equal(AgentRerunOutcome.Requested, (await host.Operator.RerunAsync(failed.JobId, "alice", "the node threw")).Outcome);
                break;
        }
        await host.DrainAsync();
    }

    [Fact]
    public void AFanOutBranchThatCarriesACursor_IsRefused_SinceABranchRunsOneNodeAndEnds()
    {
        var state = new LoopState(Carrier.FanOut);
        var counted = new NodeResult<LoopState>.Continue("Leaf", state) { Cursor = RouteCursor.Empty.With("stray", 7) };

        var refused = Assert.Throws<InvalidNodeResultException>(
            () => new NodeResult<LoopState>.FanOut([("only", counted)], new NodeResult<LoopState>.Continue("Body", state)));

        Assert.Equal("Branch 'only' carries the loop cursor stray=7, but a branch runs one node and ends.", refused.Reason);
    }

    [Fact]
    public void ANodeAWakeReachesBeforeItsDelayEnds_ReleasesTheDelayAgain_WithTheCursorItsRouteCommitted()
    {
        var cursor = RouteCursor.Empty.With("loop", 2);
        var early = new SlotWork.RunNode("Body", StateAddress.Of(new byte[32], "{}"u8), Due: DateTimeOffset.UnixEpoch.AddHours(1), Cursor: cursor);

        var release = Assert.IsType<SlotWork.Release>(AgentRuns.At(early, DateTimeOffset.UnixEpoch));

        Assert.Equal(cursor, release.Then.Cursor);
    }

    [Fact]
    public void AnEmptyCursor_IsTheDefault_AndEqualCursorsAreEqualWhateverTheOrderTheyWereBuiltIn()
    {
        var oneWay = RouteCursor.Empty.With("outer", 1).With("inner", 2);
        var otherWay = RouteCursor.Empty.With("inner", 2).With("outer", 1);

        Assert.Equal(default, RouteCursor.Empty.With("loop", 3).Without("loop"));
        Assert.Equal(default, RouteCursor.Empty.With("loop", 3).With("loop", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => RouteCursor.Empty.With("loop", -1));
        Assert.Equal(oneWay, otherWay);
        Assert.Equal(oneWay.GetHashCode(), otherWay.GetHashCode());
        Assert.Equal("inner=2,outer=1", otherWay.ToString());
        Assert.Equal((2, 0), (oneWay.PassOf("inner"), oneWay.PassOf("missing")));
    }
}

public enum Carrier
{
    Continue,
    Delay,
    Suspend,
    Effect,
    Approval,
    Child,
    FanOut,
    Hold,
    Rerun,
}

public sealed record LoopState(Carrier Carrier);

/// <summary>
/// A hand-built agent whose Body node loops <see cref="Passes"/> times by the cursor, each time through its state's
/// carrier, then leaves the loop to Done. It notes each pass it reads and how it was reached.
/// </summary>
public sealed class LoopAgent : IAgent<LoopState>
{
    public const int Passes = 3;

    private const string Loop = "body-loop";

    public static readonly string[] NodeNames = ["Body", "Leaf", "Done"];

    public static AgentDefinition Definition { get; } = new AgentDefinition<LoopState>(
        "cursor-loop", 1, "Body",
        new Dictionary<string, AgentNode<LoopState>>(StringComparer.Ordinal)
        {
            ["Body"] = (services, state, context) => ValueTask.FromResult(Body(services.GetRequiredService<NodeLog>(), state, context)),
            ["Leaf"] = (services, state, context) =>
            {
                services.GetRequiredService<NodeLog>().Note($"Leaf {context.Cursor}");
                return ValueTask.FromResult<NodeResult<LoopState>>(new NodeResult<LoopState>.Complete(state));
            },
            ["Done"] = (services, state, context) =>
            {
                services.GetRequiredService<NodeLog>().Note($"Done {context.Cursor}");
                return ValueTask.FromResult<NodeResult<LoopState>>(new NodeResult<LoopState>.Complete(state));
            },
        },
        ["payments.refund"]);

    private static NodeResult<LoopState> Body(NodeLog log, LoopState state, AgentContext context)
    {
        var pass = context.Cursor.PassOf(Loop);
        var reached = context.Wake is not null ? " woken"
            : context.Outcome<RefundReceipt>() is not null ? " after effect"
            : context.Child<LoopState>() is not null ? " after child"
            : context.Branches<LoopState>() is not null ? " join"
            : "";
        if (state.Carrier == Carrier.Rerun && pass == 2 && !log.Notes.Contains("Body 2 failed"))
        {
            log.Note("Body 2 failed");
            throw new InvalidOperationException("The second pass fails once, so an operator reruns it.");
        }
        log.Note($"Body {pass}{reached}");
        if (pass == Passes)
        {
            return new NodeResult<LoopState>.Continue("Done", state) { Cursor = context.Cursor.Without(Loop) };
        }
        var next = new NodeResult<LoopState>.Continue("Body", state) { Cursor = context.Cursor.With(Loop, pass + 1) };
        return state.Carrier switch
        {
            Carrier.Delay or Carrier.Hold => new NodeResult<LoopState>.Delay(TimeSpan.FromMinutes(5), next),
            Carrier.Suspend when context.Wake is null => NodeResult<LoopState>.Suspend.For<Approve>(state),
            Carrier.Effect or Carrier.Approval => NodeResult<LoopState>.Effect.Propose(new IssueRefund($"order-{pass}", 10m), next),
            Carrier.Child => NodeResult<LoopState>.StartChild.Of<LoopChildAgent, LoopState>(state, next),
            Carrier.FanOut => new NodeResult<LoopState>.FanOut(
                [("only", new NodeResult<LoopState>.Continue("Leaf", state))], next),
            _ => next,
        };
    }
}

/// <summary>A hand-built child agent that completes at once.</summary>
public sealed class LoopChildAgent : IAgent<LoopState>
{
    public static AgentDefinition Definition { get; } = new AgentDefinition<LoopState>(
        "cursor-loop-child", 1, "Echo",
        new Dictionary<string, AgentNode<LoopState>>(StringComparer.Ordinal)
        {
            ["Echo"] = (_, state, _) => ValueTask.FromResult<NodeResult<LoopState>>(new NodeResult<LoopState>.Complete(state)),
        });
}
