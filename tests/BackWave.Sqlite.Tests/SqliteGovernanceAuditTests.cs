using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteGovernanceAuditTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan ProbeUnderTheBusyTimeout = TimeSpan.FromSeconds(1);

    private static GovernanceRecord Record() => new()
    {
        RecordId = Guid.NewGuid(),
        Kind = GovernanceRecordKind.GrantChange,
        ActorKind = GovernanceActorKind.Application,
        Actor = "alice",
    };

    private static NewJob Job(DateTimeOffset dueTime) => new(Guid.NewGuid(), "demo", default, "orders", dueTime);

    private static ValueTask<GovernanceExportClaim> ClaimOneAsync(IGovernanceAuditStore audit)
        => audit.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest("siem", "w1", 1, TimeSpan.FromMinutes(1), T0));

    private static async Task<GovernanceRecordRow> ExportOneAsync(IGovernanceAuditStore audit)
    {
        var claim = await ClaimOneAsync(audit);
        var row = Assert.Single(claim.Records);
        Assert.Equal(GovernanceExportReportResult.Applied, await audit.ReportGovernanceExportAsync("siem", "w1", row.Sequence, T0));
        return row;
    }

    private static async Task<long> CursorAsync(IGovernanceAuditStore audit)
        => Assert.Single(await audit.ListGovernanceExportersAsync()).Cursor;

    private static SqliteTransaction BeginCallerTransaction(SqliteConnection caller)
    {
        caller.Open();
        return caller.BeginTransaction();
    }

    [Fact]
    public async Task An_append_behind_an_open_caller_append_commits_after_it_and_is_exported_after_it()
    {
        await using var temp = TempSqliteStore.Create();
        IGovernanceAuditStore audit = temp.Store;
        Assert.Empty((await ClaimOneAsync(audit)).Records);
        var (held, later) = (Record(), Record());
        await using var caller = new SqliteConnection($"Data Source={temp.Path}");
        using var transaction = BeginCallerTransaction(caller);
        Assert.Equal([GovernanceWriteResult.Recorded], await audit.AppendGovernanceRecordsAsync([held], T0, transaction));

        var append = Task.Run(async () => await audit.AppendGovernanceRecordsAsync([later], T0));
        await Task.Delay(ProbeUnderTheBusyTimeout);
        Assert.False(append.IsCompleted, "The later append returned while the caller's transaction was open.");
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery()));
        transaction.Commit();
        Assert.Equal([GovernanceWriteResult.Recorded], await append);

        var first = await ExportOneAsync(audit);
        var second = await ExportOneAsync(audit);
        Assert.Equal(new[] { held.RecordId, later.RecordId }, new[] { first.Record.RecordId, second.Record.RecordId });
        Assert.True(first.Sequence < second.Sequence, $"The held record has sequence {first.Sequence}, the later one {second.Sequence}.");
        Assert.Empty((await ClaimOneAsync(audit)).Records);
        Assert.Equal(second.Sequence, await CursorAsync(audit));
    }

    [Fact]
    public async Task An_append_behind_an_open_caller_append_that_rolls_back_is_exported_alone()
    {
        await using var temp = TempSqliteStore.Create();
        IGovernanceAuditStore audit = temp.Store;
        Assert.Empty((await ClaimOneAsync(audit)).Records);
        var (rolledBack, later) = (Record(), Record());
        await using var caller = new SqliteConnection($"Data Source={temp.Path}");
        using var transaction = BeginCallerTransaction(caller);
        Assert.Equal([GovernanceWriteResult.Recorded], await audit.AppendGovernanceRecordsAsync([rolledBack], T0, transaction));

        var append = Task.Run(async () => await audit.AppendGovernanceRecordsAsync([later], T0));
        await Task.Delay(ProbeUnderTheBusyTimeout);
        Assert.False(append.IsCompleted, "The later append returned while the caller's transaction was open.");
        transaction.Rollback();
        Assert.Equal([GovernanceWriteResult.Recorded], await append);

        var only = await ExportOneAsync(audit);
        Assert.Equal(later.RecordId, only.Record.RecordId);
        Assert.Empty((await ClaimOneAsync(audit)).Records);
        Assert.Equal(only.Sequence, await CursorAsync(audit));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = rolledBack.RecordId }));
    }

    [Fact]
    public async Task Each_WhileActive_op_behind_an_open_lift_ends_ControlEnded_and_writes_nothing()
    {
        await using var temp = TempSqliteStore.Create();
        var store = temp.Store;
        IAgentControlStore controls = store;
        var control = new NewControl
        {
            ControlId = Guid.NewGuid(),
            ScopeKind = ControlScopeKind.Level,
            ScopeKey = "run",
            ScopeValue = Guid.NewGuid().ToString("D"),
            Verb = ControlVerb.Cancel,
            Actor = "alice",
            Reason = "incident",
        };
        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(control, null, T0));
        var (waiting, cancelled) = (Job(T0.AddDays(1)), Job(T0.AddDays(1)));
        await store.EnqueueAsync(waiting, T0);
        await store.EnqueueAsync(cancelled, T0);
        var workflowId = Guid.NewGuid();
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(T0.AddDays(1))] }, T0));
        await using var caller = new SqliteConnection($"Data Source={temp.Path}");
        using var transaction = BeginCallerTransaction(caller);
        Assert.Equal(ControlLiftResult.Lifted, await controls.LiftControlAsync(control.ControlId, "bob", null, T0.AddSeconds(1), transaction));

        var wake = Task.Run(async () => await controls.WakeWhileActiveAsync(control.ControlId, waiting.JobId, "sweeper", T0.AddSeconds(2)));
        var cancel = Task.Run(async () => await controls.CancelJobWhileActiveAsync(control.ControlId, cancelled.JobId, "sweeper", T0.AddSeconds(2)));
        var mark = Task.Run(async () => await controls.MarkWorkflowCancelledWhileActiveAsync(control.ControlId, workflowId, T0.AddSeconds(2)));
        await Task.Delay(ProbeUnderTheBusyTimeout);
        Assert.False(wake.IsCompleted || cancel.IsCompleted || mark.IsCompleted, "A WhileActive op returned while the lift was open.");
        transaction.Commit();

        Assert.Equal(ControlWakeResult.ControlEnded, await wake);
        Assert.Equal(ControlCancelResult.ControlEnded, await cancel);
        Assert.Equal(ControlCancelResult.ControlEnded, await mark);
        Assert.Equal(T0.AddDays(1), (await store.GetJobAsync(waiting.JobId))!.DueTime);
        Assert.Equal(JobState.Scheduled, (await store.GetJobAsync(cancelled.JobId))!.State);
        Assert.Empty(await store.ListAuditRecordsAsync(waiting.JobId.ToString()));
        Assert.Empty(await store.ListAuditRecordsAsync(cancelled.JobId.ToString()));
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.EnqueueWorkflowAsync(
                new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(T0.AddDays(1))], IsAppend = true }, T0.AddSeconds(3)));
    }
}
