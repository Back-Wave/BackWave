using BackWave.Operations;
using BackWave.Pro;
using BackWave.Storage;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteWorkflowScaleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // SQLite rejects a statement with more than 32,766 parameters, and a workflow's member set has no
    // ceiling, so a graph read must not bind one parameter per member.
    [Fact]
    public async Task A_workflow_with_more_members_than_one_statement_binds_parameters_for_reads_and_cancels()
    {
        const int Members = 32_767;
        await using var temp = TempSqliteStore.Create();
        var workflow = new WorkflowDefinition
        {
            WorkflowId = Guid.NewGuid(),
            Members = [.. Enumerable.Range(0, Members).Select(i =>
                new NewJob(Guid.NewGuid(), "scale", default, "default", T0)
                {
                    Tags = JobTags.Empty.WithTag("member", i.ToString()),
                })],
        };
        Assert.Equal(WorkflowEnqueueResult.Ok, await temp.Store.EnqueueWorkflowAsync(workflow, T0));

        var graph = await temp.Store.GetWorkflowAsync(workflow.WorkflowId);

        Assert.NotNull(graph);
        Assert.Equal(Members, graph.Members.Count);
        Assert.All(graph.Members, member => Assert.Single(member.Tags));

        var cancel = await new BackWaveOperator(temp.Store).CancelWorkflowAsync(workflow.WorkflowId, "test", T0);

        Assert.Equal(new WorkflowCancelResult(Found: true, Members, 0), cancel);
        Assert.Equal(WorkflowStatus.Cancelled, (await temp.Store.GetWorkflowAsync(workflow.WorkflowId))!.Status);
    }
}
