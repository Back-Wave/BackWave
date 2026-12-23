using BackWave.Pro.Agents;

namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentRunsRowsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.Paused, "amber")]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.Approval, "amber")]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.Quarantined, "red")]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.BudgetExhausted, "red")]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.Signal, "amber")]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.Delay, "amber")]
    [InlineData(AgentRunStatus.Failed, null, "red")]
    [InlineData(AgentRunStatus.Running, null, "wave")]
    [InlineData(AgentRunStatus.Completed, null, "green")]
    [InlineData(AgentRunStatus.Cancelled, null, "grey")]
    [InlineData(AgentRunStatus.Drained, null, "grey")]
    public void TheChainGlyphsLastCell_TakesTheToneOfTheRunsState_AndAgreesWithTheReasonLabel(
        AgentRunStatus status, AgentWaitReason? reason, string tone)
    {
        var run = new AgentRunSummary
        {
            RunId = Guid.NewGuid(),
            Agent = "brief",
            Version = 1,
            Status = status,
            Wait = reason is { } r ? new AgentRunWait(r, Now.AddMinutes(-3)) : null,
            NodeExecutions = 4,
            StartedAt = Now.AddMinutes(-5),
            RefreshedAt = Now,
        };

        var row = AgentRunsRows.Row(run, RunSpend.None, Now);

        Assert.Equal(tone, row.Glyph.Tone);
        if (row.Why is { } why)
        {
            Assert.Equal(why.Tone, row.Glyph.Tone);
        }
    }
}
