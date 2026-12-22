using System.Text;
using BackWave.Operations;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Tests.Agents;

public sealed class AgentGovernanceTests
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(400);

    private static AgentStartOptions Tenant(string tenant) => new() { Attributes = ScopeAttributes.Empty.With("tenant", tenant) };

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static Action<AgentControlGates> Gates(GovernanceAccess? access) => gates =>
    {
        AgentTestHost.AllowEverything(gates);
        gates.AuthorizeViewGovernance = (_, _) => ValueTask.FromResult(access);
    };

    private static async Task<IReadOnlyList<GovernanceRecordRow>> ReadAllAsync(AgentOperator @operator, AgentGovernanceQuery? query = null)
    {
        var rows = new List<GovernanceRecordRow>();
        while (await @operator.ListGovernanceRecordsAsync((query ?? new()) with { After = rows.Count == 0 ? 0 : rows[^1].Sequence }) is { Count: > 0 } page)
        {
            rows.AddRange(page);
        }
        return rows;
    }

    [Fact]
    public async Task ARunStart_RecordsRunStarted_WithTheRunsAttributes()
    {
        var host = new AgentTestHost(gates: Gates(GovernanceAccess.Everything));

        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0), Tenant("acme") with { Principal = "carol", Subject = "ticket-7" });

        var started = Assert.Single(await ReadAllAsync(host.Operator, new() { RunId = runId }));
        Assert.Equal(
            (GovernanceRecordKind.RunStarted, "carol", "ticket-7", "ticker", 1, "default"),
            (started.Record.Kind, started.Record.Actor, started.Record.Subject, started.Record.Agent, started.Record.DefinitionVersion, started.Record.Deployment));
        Assert.Contains(new RunAttribute("tenant", "acme"), started.Record.RunAttributes);
        Assert.Contains(new RunAttribute(RunAttribute.RunKey, runId.ToString("D")), started.Record.RunAttributes);
        await host.DrainAsync();
        Assert.Single(await ReadAllAsync(host.Operator, new() { RunId = runId }));
    }

    [Fact]
    public async Task AQueryForOneExecution_ReturnsOnlyThatExecutionsRecords()
    {
        var host = new AgentTestHost(gates: Gates(GovernanceAccess.Everything));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 40m));
        await host.DrainAsync();
        var all = await ReadAllAsync(host.Operator, new() { RunId = runId });
        var governed = Assert.Single(all, r => r.Record.Kind == GovernanceRecordKind.EffectDecision).Record.ExecutionId!.Value;

        var one = await ReadAllAsync(host.Operator, new() { ExecutionId = governed });

        Assert.NotEmpty(one);
        Assert.True(one.Count < all.Count);
        Assert.Equal(all.Where(r => r.Record.ExecutionId == governed).Select(r => r.Sequence), one.Select(r => r.Sequence));
    }

    [Fact]
    public async Task AStart_WithAPrincipalOrSubjectOverTheTextBound_IsRejected_AndStartsNoRun()
    {
        var host = new AgentTestHost(gates: Gates(GovernanceAccess.Everything));
        var tooLong = new string('p', host.Harness.Store.Bounds.MaxGovernanceTextLength + 1);

        foreach (var options in new[] { Tenant("acme") with { Principal = tooLong }, Tenant("acme") with { Subject = tooLong } })
        {
            await Assert.ThrowsAsync<ArgumentException>(async () => await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0), options));
        }

        Assert.Empty(await ((IRunIndexStore)host.Harness.Store).FindRunsAsync("tenant", "acme", null, 10));
        Assert.Empty(await ReadAllAsync(host.Operator));
    }

    [Fact]
    public async Task ARunWhoseStartLostItsRecord_GetsItFromItsFirstNode()
    {
        var host = new AgentTestHost(gates: Gates(GovernanceAccess.Everything));
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0), Tenant("acme"));
        await AgentGovernance.PurgeAsync(host.Harness.Store, DateTimeOffset.MaxValue, TimeSpan.FromDays(1), CancellationToken.None);
        Assert.Empty(await ReadAllAsync(host.Operator, new() { RunId = runId }));

        await host.DrainAsync();

        var started = Assert.Single(await ReadAllAsync(host.Operator, new() { RunId = runId }));
        Assert.Equal(GovernanceRecordKind.RunStarted, started.Record.Kind);
        Assert.Contains(new RunAttribute("tenant", "acme"), started.Record.RunAttributes);
    }

    [Fact]
    public async Task EveryApplyLiftAndRelease_RecordsAControlChange_WithTheEpochItMovedTo()
    {
        var host = new AgentTestHost(gates: Gates(GovernanceAccess.Everything));
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Attribute("tenant", "acme")));
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(Guid.NewGuid())));
        await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "dave");
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Attribute("tenant", "acme")) with { ControlId = disable.ControlId });

        var changes = await ReadAllAsync(host.Operator, new() { Kind = GovernanceRecordKind.ControlChange });

        Assert.Equal(
            [
                (disable.ControlId, "alice", "Disable", "Applied", 1L),
                (disable.ControlId, "bob", "Disable", "Lifted", 2L),
                (quarantine.ControlId, "alice", "Quarantine", "Applied", 3L),
                (quarantine.ControlId, "dave", "Quarantine", "Lifted", 4L),
            ],
            changes.Select(c => (c.Record.RelatedId!.Value, c.Record.Actor!, c.Record.ReasonCode!, c.Record.Outcome!, c.Record.ControlEpoch!.Value)));
        Assert.Equal("tenant=acme", changes[0].Record.Resource);
    }

    public static TheoryData<string> QuarantineScopes => ["run", "tenant", "execution"];

    [Theory]
    [MemberData(nameof(QuarantineScopes))]
    public async Task AQuarantine_HoldsTheRunsRecordsPastRetention_AndTheyPurgeOneWindowAfterRelease(string level)
    {
        var host = new AgentTestHost(gates: Gates(GovernanceAccess.Everything));
        var held = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0), Tenant("acme"));
        var free = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0), Tenant("globex"));
        await host.DrainAsync();
        var scope = level switch
        {
            "run" => AgentControlScope.Run(held),
            "tenant" => AgentControlScope.Attribute("tenant", "acme"),
            _ => AgentControlScope.Execution((await host.Agents.GetRunAsync(held))!.History[0].ExecutionId),
        };
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, scope));
        var store = host.Harness.Store;

        await AgentGovernance.PurgeAsync(store, host.Harness.Now + Retention + TimeSpan.FromDays(30), Retention, CancellationToken.None);

        Assert.Single(await ReadAllAsync(host.Operator, new() { RunId = held, Kind = GovernanceRecordKind.RunStarted }));
        Assert.Empty(await ReadAllAsync(host.Operator, new() { RunId = free }));
        Assert.Single(await ReadAllAsync(host.Operator, new() { Kind = GovernanceRecordKind.ControlChange }));

        await host.Harness.AdvanceAsync(TimeSpan.FromDays(500));
        var releasedAt = host.Harness.Now;
        await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "dave");

        await AgentGovernance.PurgeAsync(store, releasedAt + Retention, Retention, CancellationToken.None);
        Assert.Single(await ReadAllAsync(host.Operator, new() { RunId = held, Kind = GovernanceRecordKind.RunStarted }));

        await AgentGovernance.PurgeAsync(store, releasedAt + Retention + TimeSpan.FromSeconds(1), Retention, CancellationToken.None);
        Assert.Empty(await ReadAllAsync(host.Operator, new() { RunId = held }));
        Assert.Empty(await ReadAllAsync(host.Operator));
    }

    [Fact]
    public async Task ACapabilityQuarantine_HoldsTheRecordsOfItsCapabilityPastRetention_UntilOneWindowAfterRelease()
    {
        var host = new AgentTestHost(gates: Gates(GovernanceAccess.Everything));
        var store = host.Harness.Store;
        GovernanceRecord Effect(string capability) => new()
        {
            RecordId = Guid.NewGuid(),
            Kind = GovernanceRecordKind.EffectDecision,
            RunId = Guid.NewGuid(),
            Capability = capability,
            Decision = GovernanceDecision.Allow,
        };
        var (refund, mail) = (Effect("payments.refund"), Effect("mail.send"));
        await store.AppendGovernanceRecordsAsync([refund, mail], host.Harness.Now);
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Capability("payments.refund")));

        await AgentGovernance.PurgeAsync(store, host.Harness.Now + Retention + TimeSpan.FromDays(30), Retention, CancellationToken.None);

        Assert.Equal([refund.RecordId], (await ReadAllAsync(host.Operator, new() { Kind = GovernanceRecordKind.EffectDecision })).Select(r => r.Record.RecordId));

        await host.Harness.AdvanceAsync(TimeSpan.FromDays(500));
        var releasedAt = host.Harness.Now;
        await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "dave");
        await AgentGovernance.PurgeAsync(store, releasedAt + Retention + TimeSpan.FromSeconds(1), Retention, CancellationToken.None);
        Assert.Empty(await ReadAllAsync(host.Operator));
    }

    [Fact]
    public async Task AControlOnAnExecution_NamesItsRun_SoTheRunsTenantReaderSeesIt()
    {
        var host = new AgentTestHost(gates: Gates(GovernanceAccess.Only(ScopeAttributes.Empty.With("tenant", "acme"))));
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0), Tenant("acme"));
        await host.DrainAsync();
        var execution = (await host.Agents.GetRunAsync(runId))!.History[0].ExecutionId;

        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(execution)));
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");

        var changes = await ReadAllAsync(host.Operator, new() { Kind = GovernanceRecordKind.ControlChange });
        Assert.Equal(
            [((Guid?)runId, (Guid?)execution, "Applied"), (runId, execution, "Lifted")],
            changes.Select(c => (c.Record.RunId, c.Record.ExecutionId, c.Record.Outcome)));
    }

    [Fact]
    public async Task AQuarantineOfAJoinListedBeforeTheForkCommits_HoldsTheRunsRecords_AndItsRecordNamesTheRun()
    {
        var host = new AgentTestHost(gates: Gates(GovernanceAccess.Everything));
        var held = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        var plan = await host.RunAttemptWithoutOutcomeAsync("w1");
        await host.Harness.Store.ReportOutcomeAsync(plan.Job.JobId, plan.WorkerId, plan.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: plan.Output);
        var join = (await host.Agents.GetRunAsync(held))!.Pending.Single(p => p.Branch is null).ExecutionId;
        Assert.Null(await host.Harness.Store.GetJobAsync(join));
        var free = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0));

        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Execution(join)) with { RunId = held });
        await AgentGovernance.PurgeAsync(host.Harness.Store, host.Harness.Now + Retention + TimeSpan.FromDays(30), Retention, CancellationToken.None);

        var change = Assert.Single(await ReadAllAsync(host.Operator, new() { Kind = GovernanceRecordKind.ControlChange }));
        Assert.Equal((quarantine.ControlId, (Guid?)held, (Guid?)join), (change.Record.RelatedId!.Value, change.Record.RunId, change.Record.ExecutionId));
        Assert.Single(await ReadAllAsync(host.Operator, new() { RunId = held, Kind = GovernanceRecordKind.RunStarted }));
        Assert.Empty(await ReadAllAsync(host.Operator, new() { RunId = free }));
    }

    [Fact]
    public async Task ARetriedQuarantineOfAnExecution_WhoseJobWasPurgedMeanwhile_IsTheSameControl()
    {
        var host = new AgentTestHost(gates: Gates(GovernanceAccess.Everything));
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0), Tenant("acme"));
        await host.DrainAsync();
        var execution = (await host.Agents.GetRunAsync(runId))!.History[0].ExecutionId;
        var request = Control(ControlVerb.Quarantine, AgentControlScope.Execution(execution));
        var applied = await host.Operator.ApplyControlAsync(request);
        var store = host.Harness.Store;
        while (await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), maxJobs: 500) > 0)
        {
        }
        Assert.Null(await store.GetJobAsync(execution));

        var retried = await host.Operator.ApplyControlAsync(request);

        Assert.Equal(applied, retried);
        Assert.Single(await ReadAllAsync(host.Operator, new() { Kind = GovernanceRecordKind.ControlChange }));
        await AgentGovernance.PurgeAsync(store, host.Harness.Now + Retention + TimeSpan.FromDays(30), Retention, CancellationToken.None);
        Assert.Single(await ReadAllAsync(host.Operator, new() { RunId = runId, Kind = GovernanceRecordKind.RunStarted }));
    }

    [Fact]
    public async Task AReaderFilteredToATenant_NeverSeesAnotherTenantsRecord()
    {
        var host = new AgentTestHost(gates: Gates(GovernanceAccess.Only(ScopeAttributes.Empty.With("tenant", "acme"))));
        var acme = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0), Tenant("acme"));
        var globex = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0), Tenant("globex"));
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Attribute("tenant", "globex")));
        await host.DrainAsync();

        Assert.Equal([acme], (await ReadAllAsync(host.Operator)).Select(r => r.Record.RunId));
        Assert.Empty(await ReadAllAsync(host.Operator, new() { RunId = globex }));
        Assert.Empty(await ReadAllAsync(host.Operator, new() { Attributes = ScopeAttributes.Empty.With("tenant", "globex") }));
        Assert.Throws<ArgumentException>(() => GovernanceAccess.Only(ScopeAttributes.Empty));
    }

    [Fact]
    public async Task TheViewGate_DeniesByDefault_AndTheDetailNeedsSensitiveData()
    {
        var unset = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await unset.Operator.ListGovernanceRecordsAsync(new()));
        var denying = new AgentTestHost(gates: Gates(null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await denying.Operator.ListGovernanceRecordsAsync(new()));

        var plain = new AgentTestHost(gates: Gates(GovernanceAccess.Everything));
        await plain.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Global));
        Assert.Null(Assert.Single(await ReadAllAsync(plain.Operator)).Record.Detail);

        var sensitive = new AgentTestHost(gates: Gates(GovernanceAccess.Everything with { ViewSensitiveData = true }));
        await sensitive.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Global));
        Assert.Equal("incident", Encoding.UTF8.GetString(Assert.Single(await ReadAllAsync(sensitive.Operator)).Record.Detail!));
    }

    [Fact]
    public async Task AnOperatorRequeueOfAnAgentSlot_IsRefusedNamingRerun_AndTheSlotNeverRunsItsAttemptAgain()
    {
        var host = new AgentTestHost();
        var t0 = host.Harness.Now;
        var store = host.Harness.Store;
        var slot = new NewJob(Guid.NewGuid(), AgentSlot.WireName, "{}"u8.ToArray(), "agents-requeue", t0);
        await store.EnqueueAsync(slot, t0);
        var leased = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [slot.Queue], 1, TimeSpan.FromMinutes(1), t0)));
        var decision = new GovernanceRecord
        {
            RecordId = GovernanceRecordIds.Derive(slot.JobId, GovernanceRecordKind.EffectDecision, leased.Attempt),
            Kind = GovernanceRecordKind.EffectDecision,
            ExecutionId = slot.JobId,
            Attempt = leased.Attempt,
            Decision = GovernanceDecision.Allow,
            ControlEpoch = 0,
        };
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(decision, t0));
        await store.ReportOutcomeAsync(slot.JobId, "w1", leased.Attempt, new JobOutcome.Failure(null, "boom"), t0);
        var deadLettered = (await store.GetJobAsync(slot.JobId))!;
        var @operator = new BackWaveOperator(store, host.Harness.Client.Clock, host.Registry);

        Assert.Equal(RequeueResult.Refused, await @operator.RequeueAsync(slot.JobId, "alice", t0.AddMinutes(1)));

        Assert.Contains("Rerun", host.Registry.Registrations.Single(r => r.WireName == AgentSlot.WireName).RequeueRefusal);
        var after = (await store.GetJobAsync(slot.JobId))!;
        Assert.Equal((JobState.DeadLettered, deadLettered.Attempt, deadLettered.DueTime), (after.State, after.Attempt, after.DueTime));
        Assert.Empty(await store.ClaimAsync(new ClaimRequest("w2", [slot.Queue], 1, TimeSpan.FromMinutes(1), t0.AddDays(1))));
        Assert.Equal(GovernanceWriteResult.AttemptNotLive, await store.RecordDecisionAsync(decision with { RecordId = Guid.NewGuid() }, t0.AddMinutes(2)));
        Assert.Equal(RequeueResult.NotRequeueable, await @operator.RequeueAsync(Guid.NewGuid(), "alice"));
    }
}
