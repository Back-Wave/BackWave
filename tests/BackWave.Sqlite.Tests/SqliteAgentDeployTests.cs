using System.Text.Json.Serialization;
using BackWave.Core;
using BackWave.Driver;
using BackWave.Jobs;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Sqlite.Tests;

/// <summary>
/// A deploy on one SQLite file: host v1 parks a run at a wait, then host v2, whose agent renamed the parked node,
/// takes the signal that wakes it.
/// </summary>
public sealed class SqliteAgentDeployTests
{
    [Fact]
    public async Task ARunParkedAtANodeTheDeployRenamed_FailsOnTheFirstAttemptOfItsNextSlot_WithTheFix()
    {
        await using var file = TempSqliteStore.Create();
        var clock = new DeployClock();
        var runId = await ParkAtReviewAsync(file.Store, clock);

        await using var v2 = new DeployHost(file.Path, clock, agents => agents.Add<PressReleaseV2>(o => o.Json(DeployJson.Default)));
        Assert.Equal(AgentSignalResult.Posted, await v2.Agents.SignalAsync(runId, new PressApproval("bob"), "approve-1", sender: "bob"));
        await v2.AdvanceAsync(TimeSpan.FromMinutes(20));

        var slots = (await v2.Store.GetWorkflowAsync(runId))!.Members;
        Assert.All(slots, slot => Assert.Equal((JobState.Succeeded, 1), (slot.State, slot.Attempt)));
        var run = (await v2.Agents.GetRunAsync(runId))!;
        Assert.Equal(
            (AgentRunStatus.Failed,
                "Its next position 'Review' is not in agent 'press-release' (version 2). The agent has: Approve, Publish, Write. "
                + "Add [AgentNode(MovedFrom = [\"Review\"])] to the node that replaces it."),
            (run.Status, run.FailureReason));
    }

    [Fact]
    public async Task ARunParkedAtANodeTheDeployMoved_GoesOnAtTheNodeItMovedTo_AndCompletes()
    {
        await using var file = TempSqliteStore.Create();
        var clock = new DeployClock();
        var runId = await ParkAtReviewAsync(file.Store, clock);

        await using var v2 = new DeployHost(file.Path, clock, agents => agents.Add<PressReleaseV2Moved>(o => o.Json(DeployJson.Default)));
        Assert.Equal(AgentSignalResult.Posted, await v2.Agents.SignalAsync(runId, new PressApproval("bob"), "approve-1", sender: "bob"));
        await v2.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await v2.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, "bob"), (run.Status, run.State.GetProperty("ApprovedBy").GetString()));
        Assert.Equal(["Write", "Review", "Approve", "Publish"], run.History.Select(h => h.Node));
    }

    [Fact]
    public async Task DuringARollingDeploy_AnOlderHostLeavesAStepANewerVersionRoutedToANodeItLacks_AndANewerHostRunsIt()
    {
        await using var file = TempSqliteStore.Create();
        var clock = new DeployClock();
        await using var v2 = new DeployHost(file.Store, clock, agents => agents.Add<PressReleaseV2>(o => o.Json(DeployJson.Default)));
        var runId = await v2.Agents.StartAsync<PressReleaseV2, PressRelease>(new PressRelease("launch"));
        await v2.AdvanceAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["Write", "Approve"], (await v2.Agents.GetRunAsync(runId))!.History.Select(h => h.Node));

        await using (var v1 = new DeployHost(file.Path, clock, agents => agents.Add<PressReleaseV1>(o => o.Json(DeployJson.Default))))
        {
            Assert.Equal(AgentSignalResult.Posted, await v1.Agents.SignalAsync(runId, new PressApproval("bob"), "approve-1", sender: "bob"));
            await v1.AdvanceAsync(TimeSpan.Zero);
        }
        var waiting = Assert.Single((await v2.Store.GetWorkflowAsync(runId))!.Members, slot => !slot.State.IsTerminal());
        Assert.Equal((JobState.Scheduled, 1), (waiting.State, waiting.Attempt));
        await v2.AdvanceAsync(TimeSpan.FromMinutes(1));

        var run = (await v2.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, "bob"), (run.Status, run.State.GetProperty("ApprovedBy").GetString()));
        Assert.Equal(["Write", "Approve", "Approve", "Publish"], run.History.Select(h => h.Node));
    }

    /// <summary>Starts a press release on host v1, which writes it and parks at Review for an approval, then stops host v1.</summary>
    private static async Task<Guid> ParkAtReviewAsync(SqliteJobStore store, DeployClock clock)
    {
        await using var v1 = new DeployHost(store, clock, agents => agents.Add<PressReleaseV1>(o => o.Json(DeployJson.Default)));
        var runId = await v1.Agents.StartAsync<PressReleaseV1, PressRelease>(new PressRelease("launch"));
        await v1.AdvanceAsync(TimeSpan.FromSeconds(5));
        var parked = (await v1.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal), (parked.Status, parked.Wait?.Reason));
        Assert.Equal(["Write", "Review"], parked.History.Select(h => h.Node));
        return runId;
    }
}

internal sealed class DeployClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = SqliteAgentHost.T0;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>One host of a deploy: its own agents and services, over a SQLite file another host also uses.</summary>
internal sealed class DeployHost : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private readonly DeterministicPump _pump;

    private readonly DeployClock _clock;

    private readonly SqliteJobStore? _owned;

    public DeployHost(string path, DeployClock clock, Action<AgentsBuilder> agents)
        : this(new SqliteJobStore(new SqliteStoreOptions { ConnectionString = $"Data Source={path}", AutoMigrate = true }), clock, agents, owns: true)
    {
    }

    public DeployHost(SqliteJobStore store, DeployClock clock, Action<AgentsBuilder> agents, bool owns = false)
    {
        Store = store;
        _owned = owns ? store : null;
        _clock = clock;
        var services = new ServiceCollection();
        services.UseAgents(agents);
        _services = services.BuildServiceProvider();
        var registry = new JobRegistry(_services.GetServices<JobRegistration>());
        Agents = new BackWaveClient(store, registry, clock).Agents(_services);
        var driver = new NodeDriver(new NodeOptions
        {
            WorkerId = "deploy-host",
            Policy = new DispatchPolicy.Strict([.. registry.Registrations.Select(r => r.Queue).Append("default").Distinct().Order()]),
            RetryOverrides = registry.RetryOverrides,
        });
        _pump = new DeterministicPump(driver, store, registry, _services, clock);
    }

    public SqliteJobStore Store { get; }

    public IAgentClient Agents { get; }

    public async Task AdvanceAsync(TimeSpan duration)
    {
        var target = _clock.Now + duration;
        await RunDueAsync();
        while (_clock.Now < target)
        {
            _clock.Now += TimeSpan.FromSeconds(1);
            await RunDueAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        if (_owned is not null)
        {
            await _owned.DisposeAsync();
        }
    }

    private async Task RunDueAsync()
    {
        await _pump.PumpAsync(_clock.Now);
        while (_pump.HasWorkInFlight)
        {
            await Task.Delay(5);
            await _pump.PumpAsync(_clock.Now);
        }
    }
}

public sealed record PressRelease(string Text, string? ApprovedBy = null);

[AgentSignal("press-approval")]
public sealed partial record PressApproval(string By);

[JsonSerializable(typeof(PressRelease))]
[JsonSerializable(typeof(PressApproval))]
public partial class DeployJson : JsonSerializerContext;

/// <summary>Version 1: writes the release, then parks at Review until an approval comes, then publishes it.</summary>
[Agent("press-release")]
public partial class PressReleaseV1
{
    [AgentNode(Start = true)]
    public NodeResult<PressRelease> Write(PressRelease state) => Next.Review(state with { Text = state.Text + " draft" });

    [AgentNode]
    public NodeResult<PressRelease> Review(PressRelease state, AgentContext context)
        => context.Signal<PressApproval>() is { } approval ? Next.Publish(state with { ApprovedBy = approval.By }) : Suspend.For<PressApproval>(state);

    [AgentNode]
    public NodeResult<PressRelease> Publish(PressRelease state) => Complete(state);
}

/// <summary>Version 2: renamed Review to Approve, with no move.</summary>
[Agent("press-release", Version = 2)]
public partial class PressReleaseV2
{
    [AgentNode(Start = true)]
    public NodeResult<PressRelease> Write(PressRelease state) => Next.Approve(state with { Text = state.Text + " draft" });

    [AgentNode]
    public NodeResult<PressRelease> Approve(PressRelease state, AgentContext context)
        => context.Signal<PressApproval>() is { } approval ? Next.Publish(state with { ApprovedBy = approval.By }) : Suspend.For<PressApproval>(state);

    [AgentNode]
    public NodeResult<PressRelease> Publish(PressRelease state) => Complete(state);
}

/// <summary>Version 2: renamed Review to Approve, with the move that maps runs parked at Review there.</summary>
[Agent("press-release", Version = 2)]
public partial class PressReleaseV2Moved
{
    [AgentNode(Start = true)]
    public NodeResult<PressRelease> Write(PressRelease state) => Next.Approve(state with { Text = state.Text + " draft" });

    [AgentNode(MovedFrom = ["Review"])]
    public NodeResult<PressRelease> Approve(PressRelease state, AgentContext context)
        => context.Signal<PressApproval>() is { } approval ? Next.Publish(state with { ApprovedBy = approval.By }) : Suspend.For<PressApproval>(state);

    [AgentNode]
    public NodeResult<PressRelease> Publish(PressRelease state) => Complete(state);
}
