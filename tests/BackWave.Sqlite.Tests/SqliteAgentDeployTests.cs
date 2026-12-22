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
/// A deploy on one SQLite file: a host of one build of an agent parks a run at a wait, and a host of another build,
/// which renamed or lacks the parked node, takes the signal that wakes it.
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
                "Its next position 'Review' is not in agent 'press-release' (version 2). The agent has: Write, Approve, Publish. "
                + "Add [AgentNode(MovedFrom = [\"Review\"])] to the node that replaces it. "
                + "In an AgentDefinition built by hand, map 'Review' to that node in its moved parameter."),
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

    [Fact]
    public async Task DuringARollingDeployThatAddsANodeAtTheSameVersion_AnOlderHostLeavesTheStepAtTheNewNode_AndANewerHostRunsIt()
    {
        await using var file = TempSqliteStore.Create();
        var clock = new DeployClock();
        await using var newer = new DeployHost(file.Store, clock, agents => agents.Add<PressReleaseWithLegal>(o => o.Json(DeployJson.Default)));
        var runId = await ParkAtLegalAsync(newer);

        await using (var older = new DeployHost(file.Path, clock, agents => agents.Add<PressReleaseV1>(o => o.Json(DeployJson.Default))))
        {
            Assert.Equal(AgentSignalResult.Posted, await older.Agents.SignalAsync(runId, new PressApproval("carol"), "legal-1", sender: "carol"));
            await older.AdvanceAsync(TimeSpan.Zero);
        }
        var waiting = Assert.Single((await newer.Store.GetWorkflowAsync(runId))!.Members, slot => !slot.State.IsTerminal());
        Assert.Equal((JobState.Scheduled, 1), (waiting.State, waiting.Attempt));
        await newer.AdvanceAsync(TimeSpan.FromMinutes(1));

        var run = (await newer.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, "launch draft cleared by carol"), (run.Status, run.State.GetProperty("Text").GetString()));
        Assert.Equal(["Write", "Review", "Review", "Legal", "Legal", "Publish"], run.History.Select(h => h.Node));
    }

    [Fact]
    public async Task WhenADeployThatAddedANodeAtTheSameVersionRollsBack_ARunParkedAtTheNewNodeFailsWithTheFix_WhenItsAttemptsRunOut()
    {
        await using var file = TempSqliteStore.Create();
        var clock = new DeployClock();
        Guid runId;
        await using (var newer = new DeployHost(file.Path, clock, agents => agents.Add<PressReleaseWithLegal>(o => o.Json(DeployJson.Default))))
        {
            runId = await ParkAtLegalAsync(newer);
        }

        await using var older = new DeployHost(file.Path, clock, agents => agents.Add<PressReleaseV1>(o => o.Json(DeployJson.Default)));
        Assert.Equal(AgentSignalResult.Posted, await older.Agents.SignalAsync(runId, new PressApproval("carol"), "legal-1", sender: "carol"));
        await older.AdvanceAsync(TimeSpan.FromMinutes(20));

        var slots = (await older.Store.GetWorkflowAsync(runId))!.Members;
        Assert.All(slots, slot => Assert.Equal(JobState.Succeeded, slot.State));
        Assert.Equal(RetryPolicy.Default.MaxAttempts, slots.Max(slot => slot.Attempt));
        var run = (await older.Agents.GetRunAsync(runId))!;
        Assert.Equal(
            (AgentRunStatus.Failed,
                "Its next position 'Legal' is not in agent 'press-release' (version 1), and the step has used its 10 attempts. "
                + "The agent has: Write, Review, Publish. "
                + "If a deploy added 'Legal', raise [Agent(Version)] in that deploy, so a host of the older code leaves the step for a newer host. "
                + "If a deploy renamed or removed it, add [AgentNode(MovedFrom = [\"Legal\"])] to the node that replaces it. "
                + "In an AgentDefinition built by hand, raise its version, or map 'Legal' to that node in its moved parameter."),
            (run.Status, run.FailureReason));
    }

    /// <summary>
    /// Starts a press release on a host of <see cref="PressReleaseWithLegal"/>, which writes it, parks at Review until
    /// an approval comes, and then parks at Legal, the node it added, until a sign-off comes.
    /// </summary>
    private static async Task<Guid> ParkAtLegalAsync(DeployHost host)
    {
        var runId = await host.Agents.StartAsync<PressReleaseWithLegal, PressRelease>(new PressRelease("launch"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new PressApproval("bob"), "approve-1", sender: "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));
        var parked = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal), (parked.Status, parked.Wait?.Reason));
        Assert.Equal(["Write", "Review", "Review", "Legal"], parked.History.Select(h => h.Node));
        return runId;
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

/// <summary>
/// Version 1 still: added Legal, which parks the run after Review until a sign-off comes, and did not raise the version.
/// </summary>
[Agent("press-release")]
public partial class PressReleaseWithLegal
{
    [AgentNode(Start = true)]
    public NodeResult<PressRelease> Write(PressRelease state) => Next.Review(state with { Text = state.Text + " draft" });

    [AgentNode]
    public NodeResult<PressRelease> Review(PressRelease state, AgentContext context)
        => context.Signal<PressApproval>() is { } approval ? Next.Legal(state with { ApprovedBy = approval.By }) : Suspend.For<PressApproval>(state);

    [AgentNode]
    public NodeResult<PressRelease> Legal(PressRelease state, AgentContext context)
        => context.Signal<PressApproval>() is { } signoff ? Next.Publish(state with { Text = $"{state.Text} cleared by {signoff.By}" }) : Suspend.For<PressApproval>(state);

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
