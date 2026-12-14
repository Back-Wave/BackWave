using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed class RerunRulesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly StateAddress State = StateAddress.Of(new byte[32], [1]);

    private static readonly Route Then = new("next", State);

    private static readonly AgentControlDecision Proceed = new(AgentControlMode.Proceed, [], []);

    private static JobRecord Job(JobState state, int attempt = 1, string? cause = null) => new()
    {
        JobId = Guid.NewGuid(),
        WireName = AgentSlot.WireName,
        Payload = ReadOnlyMemory<byte>.Empty,
        Queue = "default",
        State = state,
        DueTime = T0,
        Attempt = attempt,
        TerminalCause = cause,
    };

    private const string Node = "node";

    private static readonly Dictionary<string, SlotWork> Works = new()
    {
        [Node] = new SlotWork.RunNode("work", State),
        ["govern"] = new SlotWork.Govern(Guid.NewGuid(), "e", default(JsonElement), Then),
        ["branch"] = new SlotWork.RunBranch("b", "work", State),
        ["wait"] = new SlotWork.Wait("approve", null, Then),
        ["fork"] = new SlotWork.Fork([], Then),
        ["release"] = new SlotWork.Release(T0, Then),
        ["start"] = new SlotWork.StartChild(new ChildRoute("child", State, new Dictionary<string, string>()), Then),
        ["no-op"] = new SlotWork.NoOp(),
    };

    public static TheoryData<string, JobRecord, string, AgentControlMode, int, AgentRerunOutcome> Requests => new()
    {
        { "a running node", Job(JobState.Leased), Node, AgentControlMode.Proceed, 0, AgentRerunOutcome.Requested },
        { "a node waiting to retry", Job(JobState.Scheduled), Node, AgentControlMode.Proceed, 0, AgentRerunOutcome.Requested },
        { "a dead-lettered node", Job(JobState.DeadLettered), Node, AgentControlMode.Proceed, 0, AgentRerunOutcome.Requested },
        { "a quarantined node", Job(JobState.Quarantined), Node, AgentControlMode.Proceed, 0, AgentRerunOutcome.Requested },
        { "a governed step", Job(JobState.Leased), "govern", AgentControlMode.Proceed, 0, AgentRerunOutcome.Requested },
        { "under a disable", Job(JobState.Leased), Node, AgentControlMode.Disable, 0, AgentRerunOutcome.Requested },
        { "one below the cap", Job(JobState.Leased), Node, AgentControlMode.Proceed, 2, AgentRerunOutcome.Requested },
        { "a node that succeeded", Job(JobState.Succeeded), Node, AgentControlMode.Proceed, 0, AgentRerunOutcome.EndedFirst },
        { "a succeeded node under a cancel", Job(JobState.Succeeded), Node, AgentControlMode.Cancel, 3, AgentRerunOutcome.EndedFirst },
        { "a cancelled node", Job(JobState.Cancelled), Node, AgentControlMode.Proceed, 0, AgentRerunOutcome.Cancelled },
        { "under a cancel", Job(JobState.Leased), Node, AgentControlMode.Cancel, 0, AgentRerunOutcome.Cancelled },
        { "under a quarantine", Job(JobState.Leased), Node, AgentControlMode.Quarantine, 0, AgentRerunOutcome.Quarantined },
        { "under a drain", Job(JobState.Leased), Node, AgentControlMode.Drain, 0, AgentRerunOutcome.Draining },
        { "a node waiting to retry under a drain", Job(JobState.Scheduled), Node, AgentControlMode.Drain, 0, AgentRerunOutcome.Draining },
        { "a branch", Job(JobState.Leased), "branch", AgentControlMode.Proceed, 0, AgentRerunOutcome.NotRerunnable },
        { "a waiting slot", Job(JobState.Leased), "wait", AgentControlMode.Proceed, 0, AgentRerunOutcome.NotRerunnable },
        { "a fork", Job(JobState.Leased), "fork", AgentControlMode.Proceed, 0, AgentRerunOutcome.NotRerunnable },
        { "a release", Job(JobState.Leased), "release", AgentControlMode.Proceed, 0, AgentRerunOutcome.NotRerunnable },
        { "a start slot", Job(JobState.Leased), "start", AgentControlMode.Proceed, 0, AgentRerunOutcome.NotRerunnable },
        { "a slot that carries nothing", Job(JobState.Leased), "no-op", AgentControlMode.Proceed, 0, AgentRerunOutcome.NotRerunnable },
        { "a gated slot", Job(JobState.AwaitingParent, attempt: 0), Node, AgentControlMode.Proceed, 0, AgentRerunOutcome.NotStarted },
        { "a slot due later", Job(JobState.Scheduled, attempt: 0), Node, AgentControlMode.Proceed, 0, AgentRerunOutcome.NotStarted },
        { "at the cap", Job(JobState.Leased), Node, AgentControlMode.Proceed, 3, AgentRerunOutcome.LimitReached },
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public void ARerunRequest_IsDecidedFromTheTargetItsWorkAndTheControls(
        string because, JobRecord target, string work, AgentControlMode mode, int lineage, AgentRerunOutcome expected)
    {
        var atRequest = mode == AgentControlMode.Proceed ? Proceed : new AgentControlDecision(mode, [], [$"{mode} run"]);
        Assert.True(expected == RerunRules.Decide(target, inClosedSegment: false, Works[work], atRequest, lineage, maxReruns: 3), because);
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public void ARerunRequestForASlotInAClosedSegment_IsRefusedBeforeEveryOtherRule(
        string because, JobRecord target, string work, AgentControlMode mode, int lineage, AgentRerunOutcome _)
    {
        var atRequest = mode == AgentControlMode.Proceed ? Proceed : new AgentControlDecision(mode, [], [$"{mode} run"]);
        Assert.True(
            AgentRerunOutcome.SegmentClosed == RerunRules.Decide(target, inClosedSegment: true, Works[work], atRequest, lineage, maxReruns: 3), because);
    }

    public static TheoryData<JobRecord, RerunResolution, bool> Ends => new()
    {
        { Job(JobState.Cancelled, cause: "operator-cancel"), RerunResolution.TokenHonored, true },
        { Job(JobState.Succeeded), RerunResolution.ReturnedAfterRequest, false },
        { Job(JobState.DeadLettered, cause: "boom"), RerunResolution.EndedBeforeRequest, true },
        { Job(JobState.Quarantined, cause: "unroutable"), RerunResolution.EndedBeforeRequest, true },
        { Job(JobState.Cancelled, cause: "Lease relinquished on attempt 1 (cancel requested)."), RerunResolution.CancelOrShutdownWon, true },
        { Job(JobState.Cancelled, cause: "Lease expired on attempt 1 (cancel requested)."), RerunResolution.CancelOrShutdownWon, true },
        { Job(JobState.Cancelled, cause: "alice"), RerunResolution.CancelOrShutdownWon, true },
    };

    [Theory]
    [MemberData(nameof(Ends))]
    public void HowTheExecutionEnded_DecidesTheResolution_AndWhetherTheRerunRunsAgain(JobRecord rerunOf, RerunResolution expected, bool runsAgain)
    {
        Assert.Equal(expected, RerunRules.Resolution(rerunOf));
        Assert.Equal(runsAgain, RerunRules.RunsAgain(rerunOf.State));
    }

    [Fact]
    public void AnExecutionThatHasNotEnded_IsNeverRunAgain()
    {
        Assert.False(RerunRules.RunsAgain(null));
        Assert.False(RerunRules.RunsAgain(JobState.Leased));
        Assert.False(RerunRules.RunsAgain(JobState.Scheduled));
    }
}
