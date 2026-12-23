using System.Text;
using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed class AgentRunTests
{
    private static readonly ResearchState Objective = new("find the cause", 0, []);

    [Fact]
    public async Task ACyclicAgent_RunsSevenSlots_AccumulatesState_AndAppendsNoSlotAfterComplete()
    {
        var host = new AgentTestHost();

        var runId = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective);
        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(runId);
        Assert.NotNull(run);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("research", run.Agent);
        Assert.Equal(2, run.Version);
        Assert.Equal(
            ["Plan", "Research", "Evaluate", "Research", "Evaluate", "Research", "Evaluate"],
            run.History.Select(h => h.Node));
        var state = run.State.Deserialize(AgentTestJson.Default.ResearchState)!;
        Assert.Equal(3, state.Round);
        Assert.Equal(
            ["plan", "research 1 attempt 1", "research 2 attempt 1", "research 3 attempt 1", "done"],
            state.Notes);

        var slots = await host.SlotsAsync(runId);
        Assert.Equal(7, slots.Count);
        Assert.All(slots, s => Assert.Equal(JobState.Succeeded, s.State));
        Assert.Equal(run.History.Select(h => h.ExecutionId).Order(), slots.Select(s => s.JobId).Order());
        Assert.Equal(7, host.Log.Runs.Count);
    }

    [Fact]
    public async Task ARun_ShowsWhoStartedItForWhat_WhereAndWhen_WhenItEnded_AndItsNodeLimit()
    {
        var host = new AgentTestHost(agentOptions: (type, options) =>
        {
            if (type == typeof(TickerAgent))
            {
                options.Limits(l => l.MaxNodeExecutions = 50);
            }
        });
        var startedAt = host.Harness.Now;
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2), new AgentStartOptions { Principal = "carol", Subject = "ticket-7" });
        var research = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective);
        await host.Harness.RunDueAsync();

        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, startedAt, (DateTimeOffset?)null), (waiting.Status, waiting.StartedAt, waiting.EndedAt));
        Assert.Equal(
            ("carol", "ticket-7", "default", (Guid?)null, (int?)50),
            (waiting.Principal, waiting.Subject, waiting.Deployment, waiting.ParentRunId, waiting.MaxNodeExecutions));

        await host.DrainAsync();

        var ended = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, startedAt), (ended.Status, ended.StartedAt));
        Assert.NotEqual(startedAt, ended.EndedAt);
        Assert.Equal((await host.Harness.Store.GetJobAsync(ended.History[^1].ExecutionId))!.TerminalAt, ended.EndedAt);
        var other = (await host.Agents.GetRunAsync(research))!;
        Assert.Equal(((string?)null, (string?)null, (int?)null), (other.Principal, other.Subject, other.MaxNodeExecutions));
    }

    [Fact]
    public async Task ARetriedAppend_ReturnsDuplicateMember_AndTheRunContinuesOnce()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective);

        var lost = await host.RunAttemptWithoutOutcomeAsync("lost-worker");
        var successor = AgentRuns.Successor(
            lost.Job.JobId, AgentSlot.RawSeed(lost.Job.Payload), "default", JobTags.Empty, host.Harness.Now);
        var retried = await host.Harness.Store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [successor], IsAppend = true }, host.Harness.Now);
        Assert.Equal(WorkflowEnqueueResult.DuplicateMember, retried);

        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Completed, run!.Status);
        Assert.Equal(7, run.History.Count);
        Assert.Equal(7, (await host.SlotsAsync(runId)).Count);
        Assert.Equal([1, 2], host.Log.Runs.Where(r => r.Node == "Plan").Select(r => r.Attempt));
    }

    [Fact]
    public async Task AStaleAttemptThatAppendsRouteA_LosesToTheCommittedRouteB_AndItsLateOutcomeIsStale()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"));

        var stale = await host.RunAttemptWithoutOutcomeAsync("stale-worker");
        Assert.Equal("A", ((SlotOutput.Continued)Decode(stale.Output)).Next);

        await host.DrainAsync();
        var late = await host.Harness.Store.ReportOutcomeAsync(
            stale.Job.JobId, stale.WorkerId, stale.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: stale.Output);
        Assert.Equal(OutcomeResult.StaleLease, late);

        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Completed, run!.Status);
        Assert.Equal(["Decide", "B"], run.History.Select(h => h.Node));
        Assert.Equal("B", run.State.Deserialize(AgentTestJson.Default.RouteState)!.Path);
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "A");
        var committed = await host.Harness.Store.GetJobOutputAsync(stale.Job.JobId);
        Assert.Equal("B", ((SlotOutput.Continued)Decode(committed!.Value)).Next);
    }

    [Theory]
    [InlineData("complete", AgentRunStatus.Completed, null)]
    [InlineData("fail", AgentRunStatus.Failed, "failed on retry")]
    public async Task AStaleContinue_ThenARetryThatEndsTheRun_LeavesTheOrphanSuccessorANoOp(
        string retry, AgentRunStatus expected, string? reason)
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<FlipAgent, RouteState>(new RouteState(retry));

        var stale = await host.RunAttemptWithoutOutcomeAsync("stale-worker");
        Assert.Equal("After", ((SlotOutput.Continued)Decode(stale.Output)).Next);
        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(expected, run!.Status);
        Assert.Equal(reason, run.FailureReason);
        Assert.Equal(["Decide"], run.History.Select(h => h.Node));
        var slots = await host.SlotsAsync(runId);
        Assert.Equal(2, slots.Count);
        Assert.All(slots, s => Assert.Equal(JobState.Succeeded, s.State));
        var orphan = slots.Single(s => s.JobId != stale.Job.JobId);
        Assert.Null(await host.Harness.Store.GetJobOutputAsync(orphan.JobId));
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "After");
    }

    [Fact]
    public async Task AStaleContinue_ThenARetryThatDeadLetters_FailsTheRun_AndTheOrphanSuccessorNeverRuns()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<FlipAgent, RouteState>(new RouteState("throw"));

        var stale = await host.RunAttemptWithoutOutcomeAsync("stale-worker");
        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Failed, run!.Status);
        Assert.StartsWith("Node 'Decide' ended DeadLettered", run.FailureReason);
        Assert.Equal(["Decide"], run.History.Select(h => h.Node));
        var slots = await host.SlotsAsync(runId);
        Assert.Equal(JobState.DeadLettered, slots.Single(s => s.JobId == stale.Job.JobId).State);
        Assert.NotEqual(JobState.DeadLettered, slots.Single(s => s.JobId != stale.Job.JobId).State);
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "After");
    }

    [Fact]
    public async Task AKillAfterTheStatePut_LeavesAnOrphanBlob_AndTheRetryContinuesTheRun()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective);
        var plan = await host.RunAttemptWithoutOutcomeAsync("plan-worker");
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            plan.Job.JobId, plan.WorkerId, plan.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: plan.Output));

        // The first Research attempt puts its state and dies before its outcome.
        var killed = await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        var orphan = ((SlotOutput.Continued)Decode(killed.Output)).State;
        var blobs = (IStateBlobStore)host.Harness.Store;
        Assert.NotNull(await blobs.GetStateBlobAsync(runId, orphan.Bytes));

        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Completed, run!.Status);
        var state = run.State.Deserialize(AgentTestJson.Default.ResearchState)!;
        Assert.Equal(
            ["plan", "research 1 attempt 2", "research 2 attempt 1", "research 3 attempt 1", "done"],
            state.Notes);
        foreach (var slot in await host.SlotsAsync(runId))
        {
            var committed = Decode((await host.Harness.Store.GetJobOutputAsync(slot.JobId))!.Value);
            Assert.NotEqual(orphan, committed switch { SlotOutput.Continued c => c.State, SlotOutput.Completed c => c.State, _ => default });
        }
        Assert.NotNull(await blobs.GetStateBlobAsync(runId, orphan.Bytes));
    }

    [Fact]
    public async Task AOneMebibyteState_RoundTrips_ByReference()
    {
        var host = new AgentTestHost();
        var text = new string('x', 1024 * 1024);

        var runId = await host.Agents.StartAsync<BigAgent, BigState>(new BigState(text));
        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Completed, run!.Status);
        Assert.Equal(text + "!", run.State.Deserialize(AgentTestJson.Default.BigState)!.Text);
        var slot = Assert.Single(await host.SlotsAsync(runId));
        Assert.True(slot.Payload.Length < 1024);
        Assert.True((await host.Harness.Store.GetJobOutputAsync(slot.JobId))!.Value.Length < 256);
    }

    [Fact]
    public async Task ATamperedStateBlob_FailsTheIntegrityCheck_Loudly()
    {
        var entropy = new FixedEntropy();
        var host = new AgentTestHost(entropy, maxAttempts: 1);
        var runId = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective);

        // Another writer puts other bytes at the address the Plan node's state will have.
        var planned = Objective with { Notes = ["plan"] };
        var address = StateAddress.Of(entropy.RunKey, JsonSerializer.SerializeToUtf8Bytes(planned, AgentTestJson.Default.ResearchState));
        var forged = JsonSerializer.SerializeToUtf8Bytes(planned with { Objective = "forged" }, AgentTestJson.Default.ResearchState);
        await ((IStateBlobStore)host.Harness.Store).PutStateBlobAsync(runId, address.Bytes, forged);

        await host.DrainAsync();

        var research = (await host.SlotsAsync(runId)).Single(s => s.JobId != entropy.RootSlotId);
        Assert.Equal(JobState.DeadLettered, research.State);
        var failure = (await host.Harness.Store.GetJobHistoryAsync(research.JobId)).Last().FailureDetail;
        Assert.Contains(nameof(AgentStateIntegrityException), failure);
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "Research");
        await Assert.ThrowsAsync<AgentStateIntegrityException>(() => host.Agents.GetRunAsync(runId).AsTask());
    }

    [Fact]
    public async Task ASeedFieldAnOlderVersionWrote_SurvivesTheCopyForward()
    {
        var entropy = new FixedEntropy();
        var host = new AgentTestHost(entropy);
        var stateBytes = JsonSerializer.SerializeToUtf8Bytes(Objective, AgentTestJson.Default.ResearchState);
        var seed = new AgentSeed(
            entropy.RunId, "research", 1, "default", "research", "user-7", null, new Dictionary<string, string>(), 0,
            host.Harness.Now, entropy.RunKey, StateAddress.Of(entropy.RunKey, stateBytes));
        var seedJson = JsonSerializer.SerializeToNode(seed, AgentJson.Default.AgentSeed)!.AsObject();
        seedJson["olderField"] = "kept by version 1";
        var rawSeed = Encoding.UTF8.GetBytes(seedJson.ToJsonString());
        var root = new NewJob(entropy.RootSlotId, AgentSlot.WireName, AgentSlot.Payload(null, rawSeed), "default", host.Harness.Now);
        Assert.Equal(WorkflowEnqueueResult.Ok, await host.Harness.Store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = entropy.RunId, Members = [root] }, host.Harness.Now));
        await ((IStateBlobStore)host.Harness.Store).PutStateBlobAsync(entropy.RunId, seed.Input.Bytes, stateBytes);

        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(entropy.RunId);
        Assert.Equal(AgentRunStatus.Completed, run!.Status);
        Assert.Equal(1, run.Version);
        var slots = await host.SlotsAsync(entropy.RunId);
        Assert.Equal(7, slots.Count);
        Assert.All(slots, s => Assert.Equal(rawSeed, AgentSlot.RawSeed(s.Payload)));
    }

    [Fact]
    public async Task GetRun_ReadsTheRunFromItsSlots_NotFromTheCoreWorkflowStatus()
    {
        var host = new AgentTestHost();
        var completed = await host.Agents.StartAsync<BigAgent, BigState>(new BigState("small"));
        var refused = await host.Agents.StartAsync<RefuseAgent, RouteState>(new RouteState("x"));
        await host.DrainAsync();

        // A member that is not on the run's chain keeps the Core workflow Running.
        var root = Assert.Single(await host.SlotsAsync(completed));
        var unrelated = new NewJob(Guid.NewGuid(), AgentSlot.WireName, root.Payload, "default", host.Harness.Now.AddDays(1));
        await host.Harness.Store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = completed, Members = [unrelated], IsAppend = true }, host.Harness.Now);

        Assert.Equal(WorkflowStatus.Running, (await host.Harness.Store.GetWorkflowAsync(completed))!.Status);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(completed))!.Status);

        Assert.Equal(WorkflowStatus.Succeeded, (await host.Harness.Store.GetWorkflowAsync(refused))!.Status);
        var failed = (await host.Agents.GetRunAsync(refused))!;
        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.Equal("refused x", failed.FailureReason);
        Assert.Equal("x", failed.State.Deserialize(AgentTestJson.Default.RouteState)!.Path);
    }

    [Fact]
    public async Task AStartInTheCallersTransaction_StoresTheRunOnlyWhenTheTransactionCommits()
    {
        var host = new AgentTestHost();

        Guid rolledBackRun;
        using (var rolledBack = host.Harness.BeginTransaction())
        {
            rolledBackRun = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective, transaction: rolledBack);
            await rolledBack.RollbackAsync();
        }
        Guid committedRun;
        using (var committed = host.Harness.BeginTransaction())
        {
            committedRun = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective, transaction: committed);
            Assert.Null(await host.Agents.GetRunAsync(committedRun));
            await committed.CommitAsync();
        }
        await host.DrainAsync();

        Assert.Null(await host.Agents.GetRunAsync(rolledBackRun));
        Assert.Empty(await host.Harness.Store.FindRunsAsync(RunAttribute.RunKey, rolledBackRun.ToString("D"), null, 10));
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(committedRun))!.Status);
    }

    [Fact]
    public async Task ARolledBackStart_LeavesNoStateBlob_NoIndexRow_AndNoSlot()
    {
        var entropy = new FixedEntropy();
        var host = new AgentTestHost(entropy);
        var address = StateAddress.Of(entropy.RunKey, JsonSerializer.SerializeToUtf8Bytes(Objective, AgentTestJson.Default.ResearchState));
        var blobs = (IStateBlobStore)host.Harness.Store;

        using (var rolledBack = host.Harness.BeginTransaction())
        {
            await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective, transaction: rolledBack);
            await rolledBack.RollbackAsync();
        }

        Assert.Null(await blobs.GetStateBlobAsync(entropy.RunId, address.Bytes));
        Assert.Empty(await host.Harness.Store.FindRunsAsync(ReservedKeys.All, "*", null, 10));
        Assert.Null(await host.Harness.Store.GetWorkflowAsync(entropy.RunId));
        Assert.Null(await host.Harness.Store.GetJobAsync(entropy.RootSlotId));
        var runId = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective);
        Assert.Equal(entropy.RunId, runId);
        Assert.NotNull(await blobs.GetStateBlobAsync(runId, address.Bytes));
    }

    [Fact]
    public async Task ACancelThatCommitsWhileTheStartsTransactionIsOpen_StillEndsTheRun_BeforeANodeRuns()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var acme = new AgentStartOptions { Attributes = ScopeAttributes.Empty.With("tenant", "acme") };

        Guid runId;
        using (var transaction = host.Harness.BeginTransaction())
        {
            runId = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective, acme, transaction);
            await host.Operator.ApplyControlAsync(new AgentControlRequest
            {
                Verb = ControlVerb.Cancel, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "alice", Reason = "incident",
            });
            await host.Harness.RunDueAsync();
            await transaction.CommitAsync();
        }
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Empty(host.Log.Runs);
    }

    [Fact]
    public async Task AStartInATransaction_OnAStoreThatCannotEnlist_ThrowsNotSupported_AndStoresNothing()
    {
        var host = new AgentTestHost();
        var store = new AgentHoldTests.HookedHoldStore(host.Harness.Store) { Transactional = false };
        var agents = new BackWaveClient(store, host.Registry, host.Harness.Client.Clock).Agents(host.Services);

        using var transaction = host.Harness.BeginTransaction();
        await Assert.ThrowsAsync<NotSupportedException>(
            () => agents.StartAsync<ResearchAgent, ResearchState>(Objective, transaction: transaction).AsTask());
        await transaction.CommitAsync();

        Assert.Empty(await host.Harness.Store.FindRunsAsync(ReservedKeys.All, "*", null, 10));
    }

    [Fact]
    public async Task GetRun_IsRunningWhileASlotIsDue_AndWaitReturnsTheFinalRun()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective);

        var running = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Running, running!.Status);
        Assert.Empty(running.History);
        Assert.Equal(["Plan"], running.Pending.Select(h => h.Node));
        Assert.Equal(Objective.Objective, running.State.Deserialize(AgentTestJson.Default.ResearchState)!.Objective);

        await host.DrainAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.WaitAsync(runId, cancellationToken: timeout.Token)).Status);
        Assert.Null(await host.Agents.GetRunAsync(Guid.NewGuid()));
    }

    [Fact]
    public void AResultThatRoutesToAnUnknownNode_IsInvalid()
    {
        var agent = (RegisteredAgent<RouteState>)RouteAgent.Definition.Bind(AgentTestJson.Default);

        Assert.Throws<InvalidNodeResultException>(() => agent.Lower(new NodeResult<RouteState>.Continue("Nowhere", new RouteState("x")), DateTimeOffset.UnixEpoch, RouteCursor.Empty));
    }

    [Fact]
    public void LineageIds_AreStable_AndDifferByParentAndLabel()
    {
        var parent = Guid.Parse("0193a1b2-0000-7000-8000-000000000002");

        Assert.Equal(LineageIds.Derive(parent, "next"), LineageIds.Derive(parent, "next"));
        Assert.NotEqual(LineageIds.Derive(parent, "next"), LineageIds.Derive(parent, "join"));
        Assert.NotEqual(LineageIds.Derive(parent, "next"), LineageIds.Derive(LineageIds.Derive(parent, "next"), "next"));
        var longLabel = new string('x', 10_000);
        Assert.Equal(LineageIds.Derive(parent, longLabel), LineageIds.Derive(parent, longLabel));
        Assert.NotEqual(LineageIds.Derive(parent, longLabel), LineageIds.Derive(parent, longLabel + "y"));
    }

    [Fact]
    public void ADefaultStateAddress_HashesAndEqualsOnlyItself()
    {
        var address = StateAddress.Of(new byte[32], "{}"u8);

        Assert.Equal(default(StateAddress).GetHashCode(), default(StateAddress).GetHashCode());
        Assert.Equal(default, default(StateAddress));
        Assert.NotEqual(address, default);
    }

    private static SlotOutput Decode(ReadOnlyMemory<byte> output)
        => JsonSerializer.Deserialize(output.Span, AgentJson.Default.SlotOutput)!;
}
