using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteAgentPrefixTests
{
    private const string Prefix = "myagents";

    [Fact]
    public async Task ARunUnderACustomPrefix_TakesItsSignals_IsHeldAndLifted_KeepsItsBudget_AndContinues()
    {
        await using var host = SqliteAgentHost.Start(tablePrefix: Prefix, nodesPerSegment: 1);
        var runId = await host.Agents.StartAsync<SqliteCollectorAgent, CollectState>(new CollectState([], 2));
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));
        var second = Assert.Single((await host.Agents.GetRunAsync(runId))!.Segments, segment => segment != runId);
        Assert.Equal(
            AgentBudgetSetResult.Created,
            await host.Operator.SetBudgetAsync(new AgentBudgetRequest
            {
                Scope = AgentBudgetScope.Run(runId), Unit = "cents", Mode = BudgetMode.Hard, Limit = 100, Actor = "alice",
            }));
        var disable = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Run(runId), Actor = "alice", Reason = "incident",
        });
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Answer("alice"), "answer-a", sender: "alice"));
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Answer("bob"), "answer-b", sender: "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);

        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.LiftControlAsync(disable.ControlId, "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["alice", "bob"], run.State.GetProperty("Answers").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal([runId, second], run.Segments.Take(2));
        var third = Assert.Single(run.Segments.Skip(2));
        Assert.Equal(["answer-a"], (await host.Store.ListSignalsAsync(second)).Select(s => s.DedupeKey));
        Assert.Equal(["answer-b"], (await host.Store.ListSignalsAsync(third)).Select(s => s.DedupeKey));
        var kinds = (await host.Operator.ListGovernanceRecordsAsync(new AgentGovernanceQuery { RunId = runId })).Select(r => r.Record.Kind).ToList();
        Assert.Contains(GovernanceRecordKind.RunStarted, kinds);
        Assert.Contains(GovernanceRecordKind.BudgetEvent, kinds);
        Assert.Equal(2, kinds.Count(kind => kind == GovernanceRecordKind.ControlChange));

        await using var connection = await host.OpenAsync();
        Assert.Equal(SqliteValueCodec.ToText(third), await ScalarAsync(connection, $"SELECT workflow_id FROM {Prefix}_agent_budgets"));
        Assert.Equal(
            new HashSet<(string, string)> { (SqliteValueCodec.ToText(runId), SqliteValueCodec.ToText(second)), (SqliteValueCodec.ToText(second), SqliteValueCodec.ToText(third)) },
            await PairsAsync(connection, $"SELECT workflow_id, continued_in FROM {Prefix}_agent_run_continuations"));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT count(*) FROM {Prefix}_agent_controls WHERE lifted_at IS NOT NULL"));
        Assert.Equal((long)kinds.Count, await ScalarAsync(connection, $"SELECT count(*) FROM {Prefix}_agent_audit"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT count(*) FROM sqlite_master WHERE name LIKE 'backwave%'"));
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static async Task<HashSet<(string, string)>> PairsAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var pairs = new HashSet<(string, string)>();
        while (await reader.ReadAsync())
        {
            pairs.Add((reader.GetString(0), reader.GetString(1)));
        }
        return pairs;
    }
}
