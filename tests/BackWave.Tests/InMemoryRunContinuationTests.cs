using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Tests;

public sealed class InMemoryRunContinuationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ABudgetSetOpenInATransaction_ThatAContinueOvertakes_FailsItsCommit_AndCreatesNothing()
    {
        var store = new InMemoryJobStore();
        var runId = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            Segment(runId), T0, new byte[StateBlobAddress.Length], "{}"u8.ToArray(), [new(RunAttribute.RunKey, runId.ToString("D"))]));
        var added = new NewBudget { BudgetKey = $"run-{runId:N}/calls", Mode = BudgetMode.Soft, Unit = "calls", Limit = 5, WorkflowId = runId };
        using var transaction = store.BeginTransaction();
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(added, null, T0, transaction));

        Assert.Equal(WorkflowEnqueueResult.Ok, await store.ContinueRunAsync(
            new RunContinuation
            {
                RunId = runId,
                From = runId,
                Segment = Segment(Guid.NewGuid()),
                Attributes = [],
                States = [],
                OutputAddress = Enumerable.Repeat((byte)7, StateBlobAddress.Length).ToArray(),
                Output = "{}"u8.ToArray(),
            },
            T0));

        Assert.Throws<InvalidOperationException>(transaction.Commit);
        Assert.Empty(await store.GetBudgetsAsync([added.BudgetKey]));
    }

    private static WorkflowDefinition Segment(Guid workflowId)
        => new() { WorkflowId = workflowId, Members = [new NewJob(Guid.NewGuid(), "agent-slot", "{}"u8.ToArray(), "default", T0)] };
}
