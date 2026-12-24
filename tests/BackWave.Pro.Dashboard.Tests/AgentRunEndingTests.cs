using BackWave.Pro.Agents;
using Decide = BackWave.Pro.Agents.AgentSlotDecision;
using Status = BackWave.Pro.Agents.AgentSlotStatus;

namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentRunEndingTests
{
    public static TheoryData<string, string> Endings => new()
    {
        { "completed", "green" },
        { "failed", "red" },
        { "dead-lettered", "red" },
        { "cancelled at node start", "navy" },
        { "cancelled before its first visit", "navy" },
        { "quarantined before its next attempt", "red" },
        { "quarantined before its first visit", "red" },
        { "cancelled while it ran", "navy" },
        { "cancelled at append", "navy" },
        { "drained", "green" },
        { "limit exceeded", "green" },
        { "refused", "red" },
    };

    [Theory]
    [MemberData(nameof(Endings))]
    public void TheStepThatEndedARun_ReadsTheSame_InTheGraphTheStepListAndTheTimeline(string ending, string tone)
    {
        var (chain, status) = Ended(ending);
        var run = Fixtures.Run(chain, status);
        var entries = AgentSteps.Build(chain.Slots, showSystem: false, limit: null);
        var last = entries.OfType<StepEntry.Step>().Last().Slot;

        var node = AgentGraph.Observe("A", ["A", "B"], chain.Slots, run).Nodes.Single(n => n.Key == GraphKey.Of(last));
        var row = AgentTimeline.Build(run, chain.Slots, entries, new Dictionary<Guid, IReadOnlyList<AttemptRow>>(), null, chain.Clock, compress: true, showSystem: false)
            .Rows.OfType<TimelineRow.Line>().Single(l => l.Select == last.ExecutionId);
        var look = AgentRunMarkup.Look(last);

        Assert.Equal(
            (tone, tone, tone, look.Icon.Value),
            (AgentRunMarkup.Tone(node.State), look.Tone, row.Tone, AgentRunMarkup.Icon(node.State).Value));
        Assert.Equal(tone == "red", node.Failures > 0);
    }

    private static (SlotChain Chain, AgentRunStatus Status) Ended(string ending)
    {
        var chain = new SlotChain();
        switch (ending)
        {
            case "completed":
                chain.Node("A", new Decide.Continue("B"));
                chain.Node("B", new Decide.Complete());
                return (chain, AgentRunStatus.Completed);
            case "failed":
                chain.Node("A", new Decide.Continue("B"));
                chain.Node("B", new Decide.Fail("the order was not found"));
                return (chain, AgentRunStatus.Failed);
            case "dead-lettered":
                chain.Node("A", new Decide.Continue("B"));
                chain.Node("B", null, Status.Failed, attempts: 3);
                return (chain, AgentRunStatus.Failed);
            case "cancelled at node start":
                var until = chain.Clock.AddSeconds(40);
                chain.Node("A", new Decide.Delay(until, "A"));
                chain.Pass(new Decide.Release(until, "A"));
                chain.Node("A", null, Status.Cancelled, attempts: 0);
                return (chain, AgentRunStatus.Cancelled);
            case "cancelled before its first visit":
                var later = chain.Clock.AddSeconds(40);
                chain.Node("A", new Decide.Delay(later, "B"));
                chain.Pass(new Decide.Release(later, "B"));
                chain.Node("B", null, Status.Cancelled, attempts: 0);
                return (chain, AgentRunStatus.Cancelled);
            case "quarantined before its next attempt":
                chain.Node("A", new Decide.Continue("B"));
                chain.Node("B", new Decide.Continue("A"));
                chain.Node("A", null, Status.Failed, attempts: 0);
                return (chain, AgentRunStatus.Failed);
            case "quarantined before its first visit":
                chain.Node("A", new Decide.Continue("B"));
                chain.Node("B", null, Status.Failed, attempts: 0);
                return (chain, AgentRunStatus.Failed);
            case "cancelled while it ran":
                chain.Node("A", new Decide.Continue("B"));
                chain.Node("B", null, Status.Cancelled);
                return (chain, AgentRunStatus.Cancelled);
            case "cancelled at append":
                chain.Node("A", new Decide.Continue("B"));
                chain.Node("B", new Decide.End(AgentRunStatus.Cancelled, ["The run was cancelled."]) { NodeRan = true });
                return (chain, AgentRunStatus.Cancelled);
            case "drained":
                var due = chain.Clock.AddSeconds(40);
                chain.Node("A", new Decide.Delay(due, "A"));
                chain.Pass(new Decide.Release(due, "A"));
                chain.Node("A", new Decide.End(AgentRunStatus.Drained, ["Drain run"]));
                return (chain, AgentRunStatus.Drained);
            case "limit exceeded":
                chain.Node("A", new Decide.Continue("B"));
                chain.Node("B", new Decide.End(AgentRunStatus.Failed, ["LimitExceeded: the run has started 1 node executions."]));
                return (chain, AgentRunStatus.Failed);
            default:
                chain.Node("A", new Decide.Continue("B"));
                chain.Node("B", new Decide.Refuse("B", "the agent has no node B"));
                return (chain, AgentRunStatus.Failed);
        }
    }
}
