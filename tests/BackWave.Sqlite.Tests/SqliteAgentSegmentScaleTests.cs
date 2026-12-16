using System.Diagnostics;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Xunit.Abstractions;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteAgentSegmentScaleTests(ITestOutputHelper output)
{
    private const int Segments = 3;
    private static readonly int NodesPerSegment = new AgentLimits().NodesPerSegment;
    private static readonly int Nodes = Segments * NodesPerSegment - 1;

    [Fact]
    public async Task ARunOfThreeSegmentsOfAThousandMembers_ReadsEverySegmentAndNode_AndACancelEndsEveryMember()
    {
        await using var host = SqliteAgentHost.Start();
        var clock = Stopwatch.StartNew();
        var runId = await host.Agents.StartAsync<SqliteTallyAgent, TallyState>(new TallyState(1, Nodes));
        for (var pumps = 0; host.Log.Count < Nodes; pumps++)
        {
            Assert.True(pumps < 2 * Nodes, $"The run ran {host.Log.Count} of {Nodes} nodes in {pumps} pumps.");
            await host.AdvanceAsync(TimeSpan.Zero);
        }
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));
        var driven = clock.Elapsed;

        var run = (await host.Agents.GetRunAsync(runId))!;
        var read = clock.Elapsed - driven;

        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal), (run.Status, run.Wait?.Reason));
        Assert.Equal(Segments, run.Segments.Count);
        Assert.Equal(runId, run.Segments[0]);
        Assert.Equal(Nodes, run.Totals.NodeExecutions);
        Assert.Equal(Enumerable.Repeat("Count", Nodes), run.History.Select(h => h.Node));
        var members = await host.MembersAsync(run);
        output.WriteLine($"members per segment: {string.Join(", ", members.Select(m => m.Count))}");
        Assert.All(members, segment => Assert.True(segment.Count >= 1_000, $"A segment has {segment.Count} members."));
        Assert.Single(members.SelectMany(segment => segment), slot => !slot.State.IsTerminal());

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel, Scope = AgentControlScope.Run(runId), Actor = "alice", Reason = "incident",
        });
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));
        var cancelled = (await host.Agents.GetRunAsync(runId))!;
        var total = clock.Elapsed;

        Assert.Equal(AgentRunStatus.Cancelled, cancelled.Status);
        Assert.Equal(run.Segments, cancelled.Segments);
        Assert.All(
            (await host.MembersAsync(cancelled)).SelectMany(segment => segment),
            slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
        output.WriteLine($"drive {driven.TotalSeconds:F1} s, read {read.TotalSeconds:F2} s, cancel and read {(total - driven - read).TotalSeconds:F2} s, total {total.TotalSeconds:F1} s");
    }
}
