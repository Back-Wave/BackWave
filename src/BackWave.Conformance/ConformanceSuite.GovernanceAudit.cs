using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    // ── §5.19 Governance audit ──────────────────────────────────────────────────

    private static readonly TimeSpan AuditWindow = TimeSpan.FromDays(10);

    /// <summary>
    /// Gates a governance audit clause on <see cref="ConformanceCapabilities.GovernanceAudit"/>. Fails the clause
    /// when the declaration and the store disagree, in either direction; otherwise writes the "skipped" line
    /// when the capability is not declared.
    /// </summary>
    private bool ProvidesGovernanceAudit(
        IJobStore store, [NotNullWhen(true)] out IGovernanceAuditStore? audit, [CallerMemberName] string clause = "")
    {
        audit = store as IGovernanceAuditStore;
        var declared = Capabilities.HasFlag(ConformanceCapabilities.GovernanceAudit);
        if (declared && audit is null)
        {
            Assert.Fail(
                $"{clause}: {nameof(Capabilities)} declares {ConformanceCapabilities.GovernanceAudit}, but the store does "
                + $"not implement {nameof(IGovernanceAuditStore)}. Implement it, or drop "
                + $"{ConformanceCapabilities.GovernanceAudit} from {nameof(Capabilities)}.");
        }
        if (audit is not null && !declared)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IGovernanceAuditStore)}, but {nameof(Capabilities)} does not "
                + $"declare {ConformanceCapabilities.GovernanceAudit}. Add {ConformanceCapabilities.GovernanceAudit} to "
                + $"{nameof(Capabilities)}.");
        }
        return Declares(ConformanceCapabilities.GovernanceAudit, clause);
    }

    private static GovernanceRecord AuditRecord(
        Guid? runId = null, GovernanceRecordKind kind = GovernanceRecordKind.GrantChange, params RunAttribute[] attributes)
        => new()
        {
            RecordId = Guid.NewGuid(),
            Kind = kind,
            RunId = runId,
            ActorKind = GovernanceActorKind.Application,
            Actor = "alice",
            RunAttributes = attributes,
        };

    private static GovernanceRecord Decision(
        JobRecord slot, long epoch, GovernanceDecision decision = GovernanceDecision.Allow, int? attempt = null)
        => new()
        {
            RecordId = GovernanceRecordIds.Derive(slot.JobId, GovernanceRecordKind.EffectDecision, attempt ?? slot.Attempt),
            Kind = GovernanceRecordKind.EffectDecision,
            RunId = slot.WorkflowId,
            ExecutionId = slot.JobId,
            Attempt = attempt ?? slot.Attempt,
            ActionId = slot.JobId,
            ActorKind = GovernanceActorKind.Agent,
            Effect = "refund",
            Decision = decision,
            ControlEpoch = epoch,
        };

    private static GovernanceRecord OutcomeOf(GovernanceRecordRow decision, GovernanceRecordKind kind = GovernanceRecordKind.Outcome) => new()
    {
        RecordId = GovernanceRecordIds.Derive(decision.Record.ExecutionId!.Value, kind, decision.Record.Attempt!.Value),
        Kind = kind,
        RunId = decision.Record.RunId,
        ExecutionId = decision.Record.ExecutionId,
        Attempt = decision.Record.Attempt,
        RelatedId = decision.Record.RecordId,
        Outcome = kind == GovernanceRecordKind.Outcome ? "Succeeded" : null,
    };

    /// <summary>Enqueues one job and leases it, the slot whose attempt a decision fences on.</summary>
    private static async Task<JobRecord> LeaseSlotAsync(IJobStore store, DateTimeOffset now)
    {
        var job = Job(queue: $"audit-{Guid.NewGuid():N}");
        await store.EnqueueAsync(job, now);
        return Assert.Single(await ClaimAsync(store, now, queue: job.Queue));
    }

    private static async Task<IReadOnlyList<GovernanceRecordRow>> ListAllAsync(IGovernanceAuditStore audit, GovernanceRecordQuery query)
    {
        var rows = new List<GovernanceRecordRow>();
        while (await audit.ListGovernanceRecordsAsync(query with { After = rows.Count == 0 ? 0 : rows[^1].Sequence }) is { Count: > 0 } page)
        {
            rows.AddRange(page);
        }
        return rows;
    }

    private static async Task PurgeAllAsync(IGovernanceAuditStore audit, DateTimeOffset cutoff)
    {
        while (await audit.PurgeGovernanceRecordsAsync(cutoff, 500) > 0)
        {
        }
    }

    /// <summary>
    /// Certifies that a record reads back field for field, the detail byte for byte, with a sequence and the
    /// instant it was written, and its run's audit attributes.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ARecordReadsBackFieldForField()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var record = new GovernanceRecord
        {
            RecordId = Guid.NewGuid(),
            Kind = GovernanceRecordKind.Outcome,
            RunId = runId,
            SegmentId = Guid.NewGuid(),
            ExecutionId = Guid.NewGuid(),
            Attempt = 3,
            ActionId = Guid.NewGuid(),
            RelatedId = Guid.NewGuid(),
            ActorKind = GovernanceActorKind.Agent,
            Actor = "research",
            Subject = "ticket-7",
            Agent = "research-agent",
            DefinitionVersion = 2,
            Deployment = "eu-1",
            Capability = "payments.refund",
            Effect = "issue-refund",
            Resource = "order-42",
            PolicyVersion = "p-9",
            Decision = GovernanceDecision.RequireApproval,
            Outcome = "Succeeded",
            ReasonCode = "BoundExceeded",
            ActionHash = "ab12",
            ApprovalId = Guid.NewGuid(),
            ControlEpoch = 41,
            Detail = BlobContent(300, seed: 5),
            RunAttributes = [new("tenant", "acme"), new(RunAttribute.RunKey, runId.ToString("D"))],
        };

        Assert.Equal([GovernanceWriteResult.Recorded], await audit.AppendGovernanceRecordsAsync([record], T0.AddMinutes(5)));

        var row = Assert.Single(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId }));
        Assert.True(row.Sequence > 0);
        Assert.Equal(T0.AddMinutes(5), row.RecordedAt);
        Assert.Equal(record.Detail, row.Record.Detail);
        Assert.Equal(record.RunAttributes.OrderBy(a => a.Key, StringComparer.Ordinal), row.Record.RunAttributes.OrderBy(a => a.Key, StringComparer.Ordinal));
        Assert.Equal(record with { Detail = null, RunAttributes = [] }, row.Record with { Detail = null, RunAttributes = [] });
    }

    /// <summary>
    /// Certifies that a record id is written once: a repeat in a later append, in the same append, and as a
    /// decision is AlreadyRecorded and leaves one row with the first content. A repeat adds none of its run
    /// attributes to the run.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ARepeatedRecordId_IsAlreadyRecorded_AndStoresOneRow()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var slot = await LeaseSlotAsync(store, T0);
        var epoch = await ((IAgentControlStore)store).ReadControlEpochAsync();
        var decision = Decision(slot, epoch);
        var record = AuditRecord(Guid.NewGuid());

        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(decision, T0));
        Assert.Equal(GovernanceWriteResult.AlreadyRecorded, await audit.RecordDecisionAsync(decision with { Decision = GovernanceDecision.Deny }, T0));
        Assert.Equal(
            [GovernanceWriteResult.AlreadyRecorded, GovernanceWriteResult.Recorded, GovernanceWriteResult.AlreadyRecorded],
            await audit.AppendGovernanceRecordsAsync([decision, record, record with { Actor = "bob" }], T0));
        Assert.Equal([GovernanceWriteResult.AlreadyRecorded], await audit.AppendGovernanceRecordsAsync([record], T0.AddSeconds(1)));
        Assert.Equal(
            [GovernanceWriteResult.AlreadyRecorded],
            await audit.AppendGovernanceRecordsAsync([record with { RunAttributes = [new("tenant", "globex")] }], T0.AddSeconds(2)));

        var stored = await ListAllAsync(audit, new GovernanceRecordQuery { ExecutionId = slot.JobId });
        Assert.Equal(GovernanceDecision.Allow, Assert.Single(stored).Record.Decision);
        var others = await ListAllAsync(audit, new GovernanceRecordQuery { RunId = record.RunId });
        var first = Assert.Single(others);
        Assert.Equal((record.RecordId, "alice"), (first.Record.RecordId, first.Record.Actor));
        Assert.Empty(first.Record.RunAttributes);
    }

    /// <summary>
    /// Certifies the epoch fence: a decision made under an epoch that an apply has since moved is EpochMoved and
    /// stores nothing, and the same decision under the current epoch is Recorded.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ADecisionUnderAMovedEpoch_IsEpochMoved_AndStoresNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var controls = Assert.IsAssignableFrom<IAgentControlStore>(store);
        var slot = await LeaseSlotAsync(store, T0);
        var decidedUnder = await controls.ReadControlEpochAsync();
        await controls.ApplyControlAsync(Control(), null, T0);

        Assert.Equal(GovernanceWriteResult.EpochMoved, await audit.RecordDecisionAsync(Decision(slot, decidedUnder), T0));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));

        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(Decision(slot, await controls.ReadControlEpochAsync()), T0));
        Assert.Single(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
    }

    /// <summary>
    /// Certifies the attempt fence: a decision is AttemptNotLive and stores nothing when its attempt's lease has
    /// expired at the decision's instant, when it names another attempt than the job's current one, when the
    /// job is no longer leased, and when no job has the execution's id. The fence is checked before the epoch.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ADecisionOfAnAttemptThatIsNotLive_IsAttemptNotLive_AndStoresNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var controls = Assert.IsAssignableFrom<IAgentControlStore>(store);
        var slot = await LeaseSlotAsync(store, T0);
        var epoch = await controls.ReadControlEpochAsync();
        var expiry = slot.LeaseExpiry!.Value;

        Assert.Equal(GovernanceWriteResult.AttemptNotLive, await audit.RecordDecisionAsync(Decision(slot, epoch), expiry));
        Assert.Equal(GovernanceWriteResult.AttemptNotLive, await audit.RecordDecisionAsync(Decision(slot, epoch, attempt: slot.Attempt + 1), T0));
        Assert.Equal(GovernanceWriteResult.AttemptNotLive, await audit.RecordDecisionAsync(Decision(slot, epoch - 1, attempt: slot.Attempt - 1), T0));
        Assert.Equal(
            GovernanceWriteResult.AttemptNotLive,
            await audit.RecordDecisionAsync(Decision(slot, epoch) with { ExecutionId = Guid.NewGuid() }, T0));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));

        await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0);
        Assert.Equal(GovernanceWriteResult.AttemptNotLive, await audit.RecordDecisionAsync(Decision(slot, epoch), T0));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));

        var live = await LeaseSlotAsync(store, T0);
        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(Decision(live, epoch), expiry - TimeSpan.FromTicks(1)));
    }

    /// <summary>
    /// Certifies the order of the checks: the attempt fence, then the record id, then the epoch. A live attempt that
    /// repeats a recorded decision under a moved epoch is AlreadyRecorded. Once its lease expires and its job is
    /// claimed again as the next attempt, the same repeat from the old attempt is AttemptNotLive, so a zombie never
    /// reads its own earlier record as leave to go on.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_AZombieRetryOfARecordedDecision_IsAttemptNotLive()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var controls = Assert.IsAssignableFrom<IAgentControlStore>(store);
        var slot = await LeaseSlotAsync(store, T0);
        var decision = Decision(slot, await controls.ReadControlEpochAsync());
        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(decision, T0));
        await controls.ApplyControlAsync(Control(), null, T0);

        Assert.Equal(GovernanceWriteResult.AlreadyRecorded, await audit.RecordDecisionAsync(decision, T0.AddSeconds(1)));

        var afterExpiry = slot.LeaseExpiry!.Value + TimeSpan.FromSeconds(1);
        Assert.Equal(1, await store.ExpireLeasesAsync(afterExpiry, maxJobs: 32, [slot.Queue], TwoAttempts));
        var reclaimed = Assert.Single(await ClaimAsync(store, afterExpiry.AddMinutes(2), queue: slot.Queue));
        Assert.Equal(slot.Attempt + 1, reclaimed.Attempt);

        Assert.Equal(GovernanceWriteResult.AttemptNotLive, await audit.RecordDecisionAsync(decision, afterExpiry.AddMinutes(2)));
        Assert.Single(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
    }

    /// <summary>
    /// Certifies that an approval allows one action. Two decisions of one action, in two executions, name one
    /// approval and are both Recorded. A decision of another action that names it is ApprovalUsed and stores
    /// nothing, and the same decision with another approval is Recorded. In a caller transaction, a use that is
    /// still open counts, and once it rolls back the approval is free.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_AnApproval_AllowsOneActionOnly()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var epoch = await ((IAgentControlStore)store).ReadControlEpochAsync();
        var approval = Guid.NewGuid();
        var first = await LeaseSlotAsync(store, T0);
        var again = await LeaseSlotAsync(store, T0);
        var other = await LeaseSlotAsync(store, T0);

        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(Decision(first, epoch) with { ApprovalId = approval }, T0));
        Assert.Equal(
            GovernanceWriteResult.Recorded,
            await audit.RecordDecisionAsync(Decision(again, epoch) with { ActionId = first.JobId, ApprovalId = approval }, T0));
        Assert.Equal(GovernanceWriteResult.ApprovalUsed, await audit.RecordDecisionAsync(Decision(other, epoch) with { ApprovalId = approval }, T0));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = other.JobId }));

        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(Decision(other, epoch) with { ApprovalId = Guid.NewGuid() }, T0));
        var used = await ListAllAsync(audit, new GovernanceRecordQuery { ActionId = first.JobId });
        Assert.Equal([approval, approval], used.Select(r => r.Record.ApprovalId));

        if (!store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var open = Guid.NewGuid();
        var (holder, waiter) = (await LeaseSlotAsync(store, T0), await LeaseSlotAsync(store, T0));
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(Decision(holder, epoch) with { ApprovalId = open }, T0, transaction));
            Assert.Equal(
                GovernanceWriteResult.ApprovalUsed,
                await audit.RecordDecisionAsync(Decision(waiter, epoch) with { ApprovalId = open }, T0, transaction));
            transaction.Rollback();
        }
        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(Decision(waiter, epoch) with { ApprovalId = open }, T0));
    }

    /// <summary>
    /// Certifies that the orphan cleanup keeps a control whose audit hold is open. A quarantine of a run that is
    /// gone, or of an execution that is gone, stays while a drain of the same run goes, so the release still
    /// finds the quarantine and ends its hold. The next cleanup after the release deletes it.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_TheOrphanCleanup_KeepsAControlWhoseHoldIsOpen()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var controls = Assert.IsAssignableFrom<IAgentControlStore>(store);
        var (goneRun, goneExecution) = (Guid.NewGuid(), Guid.NewGuid());
        var runHold = new GovernanceHoldScope.Runs(new RunAttribute(RunAttribute.RunKey, goneRun.ToString("D")));
        var quarantines = new[]
        {
            Control(ControlVerb.Quarantine, "run", goneRun.ToString("D"), ControlScopeKind.Level) with { AuditHold = runHold },
            Control(ControlVerb.Quarantine, "execution", goneExecution.ToString("D"), ControlScopeKind.Level) with { AuditHold = runHold },
        };
        var drain = Control(ControlVerb.Drain, "run", goneRun.ToString("D"), ControlScopeKind.Level);
        foreach (var control in quarantines.Append(drain))
        {
            Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(control, null, T0));
        }

        Assert.Equal(1, await controls.DeleteOrphanedControlsAsync());
        Assert.Null(await controls.GetControlAsync(drain.ControlId));
        foreach (var quarantine in quarantines)
        {
            Assert.NotNull(await controls.GetControlAsync(quarantine.ControlId));
            Assert.Equal(ControlLiftResult.Lifted, await controls.LiftControlAsync(quarantine.ControlId, "bob", null, T0.AddMinutes(1)));
            Assert.Equal(T0.AddMinutes(1), (await audit.GetGovernanceHoldAsync(quarantine.ControlId))!.ReleasedAt);
        }
        Assert.Equal(2, await controls.DeleteOrphanedControlsAsync());
        Assert.Empty((await controls.ReadControlsAsync()).Active);
    }

    /// <summary>
    /// Certifies that records never go with their run's jobs: the retention sweep deletes the run's workflow and
    /// index rows, and every record of the run, with its audit attributes, stays.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_RecordsSurviveThePurgeOfTheirRunsWorkflow()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var index = Assert.IsAssignableFrom<IRunIndexStore>(store);
        var runId = Guid.NewGuid();
        var tenant = new RunAttribute("tenant", $"t-{runId:N}");
        var root = WorkflowMember(queue: $"audit-{runId:N}");
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(runId, [root]), T0, BlobAddress(40), BlobContent(4), [tenant, new(RunAttribute.RunKey, runId.ToString("D"))]));
        await audit.AppendGovernanceRecordsAsync([AuditRecord(runId, GovernanceRecordKind.RunStarted, tenant), AuditRecord(runId)], T0);
        var leased = Assert.Single(await ClaimAsync(store, T0, queue: root.Queue));
        await store.ReportOutcomeAsync(leased.JobId, "w1", leased.Attempt, new JobOutcome.Success(), T0);

        while (await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), maxJobs: 500) > 0)
        {
        }

        Assert.Null(await store.GetWorkflowAsync(runId));
        Assert.Empty(await index.FindRunsAsync(tenant.Key, tenant.Value, null, 10));
        var kept = await ListAllAsync(audit, new GovernanceRecordQuery { Attributes = [tenant] });
        Assert.Equal(2, kept.Count);
        Assert.All(kept, row => Assert.Contains(tenant, row.Record.RunAttributes));
    }

    /// <summary>
    /// Certifies the hold-aware purge. Past the cutoff, the records of a run whose audit attributes an open hold
    /// names, and the records related to the hold, stay, and every other record goes. A released hold keeps them
    /// while its release is at or after the cutoff, one full window, and they go after that, with the run's audit
    /// attributes. The purge deletes no more than its cap and no record stamped at or after the cutoff. Places
    /// and releases are keyed by the hold id.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ThePurge_SkipsRecordsUnderAHold_UntilOneWindowAfterItsRelease()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var (heldRun, freeRun, holdId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var acme = new RunAttribute("tenant", $"acme-{heldRun:N}");
        var globex = new RunAttribute("tenant", $"globex-{heldRun:N}");
        var related = AuditRecord() with { RelatedId = holdId };
        await audit.AppendGovernanceRecordsAsync(
            [AuditRecord(heldRun, GovernanceRecordKind.RunStarted, acme), AuditRecord(heldRun), AuditRecord(freeRun, GovernanceRecordKind.RunStarted, globex), related],
            T0);
        var late = AuditRecord(freeRun);
        await audit.AppendGovernanceRecordsAsync([late], T0 + AuditWindow);
        var hold = new GovernanceHold { HoldId = holdId, Scope = new GovernanceHoldScope.Runs(acme), Actor = "alice", Reason = "investigation" };
        Assert.Equal(GovernanceHoldPlaceResult.Placed, await audit.PlaceGovernanceHoldAsync(hold, T0));
        Assert.Equal(GovernanceHoldPlaceResult.AlreadyPresent, await audit.PlaceGovernanceHoldAsync(hold, T0.AddSeconds(1)));
        Assert.Equal(GovernanceHoldPlaceResult.Conflict, await audit.PlaceGovernanceHoldAsync(hold with { Reason = "other" }, T0));

        Assert.InRange(await audit.PurgeGovernanceRecordsAsync(T0 + AuditWindow, 1), 0, 1);
        await PurgeAllAsync(audit, T0 + AuditWindow);

        Assert.Equal(2, (await ListAllAsync(audit, new GovernanceRecordQuery { RunId = heldRun })).Count);
        Assert.Equal([late.RecordId], (await ListAllAsync(audit, new GovernanceRecordQuery { RunId = freeRun })).Select(r => r.Record.RecordId));
        Assert.Single(await ListAllAsync(audit, new GovernanceRecordQuery { Kind = related.Kind }), r => r.Record.RecordId == related.RecordId);

        var releasedAt = T0 + 2 * AuditWindow;
        Assert.Equal(GovernanceHoldReleaseResult.Released, await audit.ReleaseGovernanceHoldAsync(holdId, "bob", releasedAt));
        Assert.Equal(GovernanceHoldReleaseResult.AlreadyReleased, await audit.ReleaseGovernanceHoldAsync(holdId, "carol", releasedAt.AddDays(1)));
        Assert.Equal(GovernanceHoldReleaseResult.NotFound, await audit.ReleaseGovernanceHoldAsync(Guid.NewGuid(), "carol", releasedAt));
        Assert.Equal(new GovernanceHoldRow(hold, T0, releasedAt, "bob"), await audit.GetGovernanceHoldAsync(holdId));

        await PurgeAllAsync(audit, releasedAt);
        Assert.Equal(2, (await ListAllAsync(audit, new GovernanceRecordQuery { RunId = heldRun })).Count);

        await PurgeAllAsync(audit, releasedAt + TimeSpan.FromMilliseconds(1));
        Assert.Empty(await ListAllAsync(audit, new GovernanceRecordQuery { RunId = heldRun }));
        Assert.DoesNotContain(await ListAllAsync(audit, new GovernanceRecordQuery { Kind = related.Kind }), r => r.Record.RecordId == related.RecordId);

        await audit.AppendGovernanceRecordsAsync([AuditRecord(heldRun)], releasedAt);
        Assert.Empty(Assert.Single(await ListAllAsync(audit, new GovernanceRecordQuery { RunId = heldRun })).Record.RunAttributes);
    }

    /// <summary>
    /// Certifies that a capability hold keeps, past the cutoff, every record whose capability is the hold's,
    /// compared ordinally, and no other record, until one full window after its release.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ACapabilityHold_KeepsTheRecordsOfItsCapability()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var capability = $"refund-{Guid.NewGuid():N}";
        var (held, otherCase, other) = (
            AuditRecord(Guid.NewGuid()) with { Capability = capability },
            AuditRecord(Guid.NewGuid()) with { Capability = capability.ToUpperInvariant() },
            AuditRecord(Guid.NewGuid()) with { Capability = $"mail-{capability}" });
        await audit.AppendGovernanceRecordsAsync([held, otherCase, other], T0);
        var hold = new GovernanceHold { HoldId = Guid.NewGuid(), Scope = new GovernanceHoldScope.Capability(capability), Actor = "alice", Reason = "incident" };
        Assert.Equal(GovernanceHoldPlaceResult.Placed, await audit.PlaceGovernanceHoldAsync(hold, T0));
        Assert.Equal(hold, (await audit.GetGovernanceHoldAsync(hold.HoldId))!.Hold);

        await PurgeAllAsync(audit, T0 + AuditWindow);

        var kept = await ListAllAsync(audit, new GovernanceRecordQuery { Kind = held.Kind });
        Assert.Contains(kept, r => r.Record.RecordId == held.RecordId);
        Assert.DoesNotContain(kept, r => r.Record.RecordId == otherCase.RecordId || r.Record.RecordId == other.RecordId);

        var releasedAt = T0 + 2 * AuditWindow;
        await audit.ReleaseGovernanceHoldAsync(hold.HoldId, "bob", releasedAt);
        await PurgeAllAsync(audit, releasedAt);
        Assert.Contains(await ListAllAsync(audit, new GovernanceRecordQuery { Kind = held.Kind }), r => r.Record.RecordId == held.RecordId);
        await PurgeAllAsync(audit, releasedAt + TimeSpan.FromMilliseconds(1));
        Assert.DoesNotContain(await ListAllAsync(audit, new GovernanceRecordQuery { Kind = held.Kind }), r => r.Record.RecordId == held.RecordId);
    }

    /// <summary>
    /// Certifies that the purge keeps every record whose relatedId is the id of a record a hold keeps, to a fixed
    /// point. A held decision keeps its outcome, which names no capability and no run, and a record related to
    /// that outcome stays too, under a capability hold and under a runs hold. The outcome of a decision no hold
    /// keeps goes.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ThePurge_KeepsTheRecordsRelatedToAKeptRecord_ToAFixedPoint()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var capability = $"refund-{Guid.NewGuid():N}";
        var tenant = new RunAttribute("tenant", $"acme-{Guid.NewGuid():N}");
        var byCapability = AuditRecord(Guid.NewGuid(), GovernanceRecordKind.EffectDecision) with { Capability = capability };
        var byRun = AuditRecord(Guid.NewGuid(), GovernanceRecordKind.EffectDecision, tenant);
        var free = AuditRecord(Guid.NewGuid(), GovernanceRecordKind.EffectDecision) with { Capability = $"mail-{capability}" };
        GovernanceRecord RelatedTo(GovernanceRecord record) => AuditRecord(kind: GovernanceRecordKind.Outcome) with { RelatedId = record.RecordId };
        var (capabilityOutcome, runOutcome, freeOutcome) = (RelatedTo(byCapability), RelatedTo(byRun), RelatedTo(free));
        var (capabilityFollowUp, runFollowUp) = (RelatedTo(capabilityOutcome), RelatedTo(runOutcome));
        await audit.AppendGovernanceRecordsAsync(
            [byCapability, byRun, free, capabilityOutcome, runOutcome, freeOutcome, capabilityFollowUp, runFollowUp], T0);
        foreach (var scope in new GovernanceHoldScope[] { new GovernanceHoldScope.Capability(capability), new GovernanceHoldScope.Runs(tenant) })
        {
            await audit.PlaceGovernanceHoldAsync(new GovernanceHold { HoldId = Guid.NewGuid(), Scope = scope, Actor = "alice", Reason = "incident" }, T0);
        }

        await PurgeAllAsync(audit, T0 + AuditWindow);

        var left = (await ListAllAsync(audit, new GovernanceRecordQuery { Kind = GovernanceRecordKind.Outcome })).Select(r => r.Record.RecordId).ToHashSet();
        Assert.Contains(capabilityOutcome.RecordId, left);
        Assert.Contains(runOutcome.RecordId, left);
        Assert.Contains(capabilityFollowUp.RecordId, left);
        Assert.Contains(runFollowUp.RecordId, left);
        Assert.DoesNotContain(freeOutcome.RecordId, left);
        Assert.Empty(await ListAllAsync(audit, new GovernanceRecordQuery { RunId = free.RunId }));
    }

    /// <summary>
    /// Certifies the purge floor of an open execution. Past the cutoff and with no hold, the effect decision of a
    /// leased slot stays with its outcome, and so does the decision of a finished member of a workflow that still
    /// runs, so a later attempt of the action and a waiting approval still find them. The decision of a finished
    /// slot, of a member of a workflow that ended, and of an unknown execution go. Once the slot and the workflow
    /// end, the next purge deletes the rest.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ThePurge_KeepsTheDecisionsOfAnOpenExecution_UntilItsJobAndItsWorkflowEnd()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var slot = await LeaseSlotAsync(store, T0);
        var finished = await LeaseSlotAsync(store, T0);
        var workflowId = Guid.NewGuid();
        var (asking, waiting) = (WorkflowMember(queue: $"audit-{workflowId:N}-a"), WorkflowMember(queue: $"audit-{workflowId:N}-b"));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(workflowId, [asking, waiting]), T0));
        var member = Assert.Single(await ClaimAsync(store, T0, queue: asking.Queue));
        var endedWorkflowId = Guid.NewGuid();
        var ended = WorkflowMember(queue: $"audit-{endedWorkflowId:N}");
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(endedWorkflowId, [ended]), T0));
        var endedMember = Assert.Single(await ClaimAsync(store, T0, queue: ended.Queue));
        var (allow, request, done) = (Decision(slot, 0), Decision(member, 0, GovernanceDecision.RequireApproval), Decision(finished, 0));
        var endedRequest = Decision(endedMember, 0, GovernanceDecision.RequireApproval);
        var unknownExecution = Decision(finished, 0) with { RecordId = Guid.NewGuid(), ExecutionId = Guid.NewGuid() };
        await audit.AppendGovernanceRecordsAsync([allow, request, done, endedRequest, unknownExecution], T0);
        var outcome = OutcomeOf(new GovernanceRecordRow(0, T0, allow), GovernanceRecordKind.OutcomeUnknown);
        await audit.AppendGovernanceRecordsAsync([outcome], T0);
        await store.ReportOutcomeAsync(finished.JobId, "w1", finished.Attempt, new JobOutcome.Success(), T0);
        await store.ReportOutcomeAsync(member.JobId, "w1", member.Attempt, new JobOutcome.Success(), T0);
        await store.ReportOutcomeAsync(endedMember.JobId, "w1", endedMember.Attempt, new JobOutcome.Success(), T0);

        await PurgeAllAsync(audit, T0 + AuditWindow);

        async Task<HashSet<Guid>> LeftAsync() => (await ListAllAsync(audit, new GovernanceRecordQuery())).Select(r => r.Record.RecordId).ToHashSet();
        var left = await LeftAsync();
        Assert.Contains(allow.RecordId, left);
        Assert.Contains(outcome.RecordId, left);
        Assert.Contains(request.RecordId, left);
        Assert.DoesNotContain(done.RecordId, left);
        Assert.DoesNotContain(endedRequest.RecordId, left);
        Assert.DoesNotContain(unknownExecution.RecordId, left);

        await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0);
        var last = Assert.Single(await ClaimAsync(store, T0, queue: waiting.Queue));
        await store.ReportOutcomeAsync(last.JobId, "w1", last.Attempt, new JobOutcome.Success(), T0);
        await PurgeAllAsync(audit, T0 + AuditWindow);

        left = await LeftAsync();
        Assert.DoesNotContain(allow.RecordId, left);
        Assert.DoesNotContain(outcome.RecordId, left);
        Assert.DoesNotContain(request.RecordId, left);
    }

    /// <summary>
    /// Certifies that the purge floor is kept by run. Past the cutoff and with no hold, the effect and signal
    /// decisions of a member whose own workflow ended stay while another workflow of the run still has a due
    /// member, and the decision of a dead-lettered member stays with its outcome, since the member can run again.
    /// The decision of a run whose members succeeded or were cancelled goes. Once the last member succeeds, the
    /// next purge deletes the decisions of that run.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ThePurge_KeepsTheDecisionsOfARun_UntilEveryMemberSucceedsOrIsCancelled()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var index = Assert.IsAssignableFrom<IRunIndexStore>(store);
        async Task<JobRecord> LeaseRunMemberAsync(Guid runId, NewJob member, byte address)
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
                Workflow(Guid.NewGuid(), [member]), T0, BlobAddress(address), BlobContent(4), [new(RunAttribute.RunKey, runId.ToString("D"))]));
            return Assert.Single(await ClaimAsync(store, T0, queue: member.Queue));
        }
        var (spanning, deadRun, settledRun) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var ended = await LeaseRunMemberAsync(spanning, WorkflowMember(queue: $"audit-{spanning:N}-a"), 41);
        var later = WorkflowMember(queue: $"audit-{spanning:N}-b");
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(Guid.NewGuid(), [later]), T0, BlobAddress(42), BlobContent(4), [new(RunAttribute.RunKey, spanning.ToString("D"))]));
        var dead = await LeaseRunMemberAsync(deadRun, WorkflowMember(queue: $"audit-{deadRun:N}"), 43);
        var cancelled = await LeaseRunMemberAsync(settledRun, WorkflowMember(queue: $"audit-{settledRun:N}"), 44);
        var records = new Dictionary<string, GovernanceRecord>
        {
            ["spanning allow"] = Decision(ended, 0) with { RunId = spanning },
            ["spanning signal"] = new()
            {
                RecordId = Guid.NewGuid(),
                Kind = GovernanceRecordKind.SignalDecision,
                RunId = spanning,
                ExecutionId = ended.JobId,
                Attempt = ended.Attempt,
                RelatedId = Guid.NewGuid(),
                ActorKind = GovernanceActorKind.Application,
                Decision = GovernanceDecision.Allow,
                ControlEpoch = 0,
            },
            ["dead-lettered allow"] = Decision(dead, 0) with { RunId = deadRun },
            ["cancelled allow"] = Decision(cancelled, 0) with { RunId = settledRun },
        };
        await audit.AppendGovernanceRecordsAsync([.. records.Values], T0);
        records["dead-lettered outcome"] = OutcomeOf(new GovernanceRecordRow(0, T0, records["dead-lettered allow"]), GovernanceRecordKind.OutcomeUnknown);
        await audit.AppendGovernanceRecordsAsync([records["dead-lettered outcome"]], T0);
        await SucceedAsync(store, ended, T0);
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(dead.JobId, "w1", dead.Attempt, new JobOutcome.Failure(null, "fatal"), T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(cancelled.JobId, "w1", cancelled.Attempt, new JobOutcome.Cancelled("stop"), T0));

        async Task<string[]> LeftAsync()
        {
            var left = (await ListAllAsync(audit, new GovernanceRecordQuery())).Select(r => r.Record.RecordId).ToHashSet();
            return [.. records.Where(r => left.Contains(r.Value.RecordId)).Select(r => r.Key).Order(StringComparer.Ordinal)];
        }
        await PurgeAllAsync(audit, T0 + AuditWindow);

        Assert.Equal(["dead-lettered allow", "dead-lettered outcome", "spanning allow", "spanning signal"], await LeftAsync());

        await SucceedAsync(store, Assert.Single(await ClaimAsync(store, T0, queue: later.Queue)), T0);
        await PurgeAllAsync(audit, T0 + AuditWindow);

        Assert.Equal(["dead-lettered allow", "dead-lettered outcome"], await LeftAsync());
    }

    /// <summary>
    /// Certifies the list: pages in ascending sequence with no duplicate and no gap, a limit below 1 is rejected
    /// and one above the cap is clamped, and the filters are exact. An attribute filter matches only records of
    /// runs whose audit attributes hold every row, so a reader filtered to one tenant never sees another
    /// tenant's record or a record that names no run.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_TheListPagesInSequenceOrder_AndFiltersExactly()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var marker = Guid.NewGuid().ToString("N");
        var acme = new RunAttribute("tenant", $"acme-{marker}");
        var globex = new RunAttribute("tenant", $"globex-{marker}");
        var region = new RunAttribute("region", $"eu-{marker}");
        var (acmeRun, globexRun) = (Guid.NewGuid(), Guid.NewGuid());
        await audit.AppendGovernanceRecordsAsync(
            [AuditRecord(acmeRun, GovernanceRecordKind.RunStarted, acme, region), AuditRecord(globexRun, GovernanceRecordKind.RunStarted, globex, region)], T0);
        var written = new List<Guid>();
        for (var i = 0; i < 250; i++)
        {
            var record = AuditRecord(i % 2 == 0 ? acmeRun : globexRun);
            written.Add(record.RecordId);
            await audit.AppendGovernanceRecordsAsync([record], T0);
        }
        await audit.AppendGovernanceRecordsAsync([AuditRecord() with { Actor = marker }], T0);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { Limit = 0 }));
        Assert.InRange((await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { Limit = int.MaxValue })).Count, 1, store.Bounds.MaxMonitorPageSize);

        var both = new List<GovernanceRecordRow>();
        var after = 0L;
        while (await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { Attributes = [region], Kind = GovernanceRecordKind.GrantChange, After = after, Limit = 7 }) is { Count: > 0 } page)
        {
            Assert.True(page.Count <= 7);
            Assert.All(page, row => Assert.True(row.Sequence > after));
            both.AddRange(page);
            after = page[^1].Sequence;
        }
        Assert.Equal(both.Select(r => r.Sequence).Order(), both.Select(r => r.Sequence));
        Assert.Equal(written, both.Select(r => r.Record.RecordId));

        var acmeOnly = await ListAllAsync(audit, new GovernanceRecordQuery { Attributes = [acme] });
        Assert.Equal(126, acmeOnly.Count);
        Assert.All(acmeOnly, row => Assert.Equal(acmeRun, row.Record.RunId));
        Assert.Empty(await ListAllAsync(audit, new GovernanceRecordQuery { Attributes = [acme, globex] }));
        Assert.Empty(await ListAllAsync(audit, new GovernanceRecordQuery { Attributes = [new("tenant", $"ACME-{marker}")] }));
        Assert.Equal(126, (await ListAllAsync(audit, new GovernanceRecordQuery { Attributes = [acme, region] })).Count);
        Assert.Equal(125, (await ListAllAsync(audit, new GovernanceRecordQuery { RunId = globexRun, Kind = GovernanceRecordKind.GrantChange })).Count);
    }

    /// <summary>
    /// Certifies that a record id filter reads that one record, so a writer told AlreadyRecorded can learn what
    /// was recorded: the first content, not its own. An unknown id reads nothing, and the filter combines with the
    /// others and with the page.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ARecordIdFilter_ReadsThatRecordAlone()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var slot = await LeaseSlotAsync(store, T0);
        var epoch = await ((IAgentControlStore)store).ReadControlEpochAsync();
        var allow = Decision(slot, epoch);
        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(allow, T0));
        await audit.AppendGovernanceRecordsAsync([AuditRecord(slot.WorkflowId), AuditRecord(slot.WorkflowId)], T0);
        Assert.Equal(GovernanceWriteResult.AlreadyRecorded, await audit.RecordDecisionAsync(Decision(slot, epoch, GovernanceDecision.Deny), T0));

        var read = Assert.Single(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = allow.RecordId }));

        Assert.Equal((allow.RecordId, GovernanceDecision.Allow), (read.Record.RecordId, read.Record.Decision));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = Guid.NewGuid() }));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = allow.RecordId, Kind = GovernanceRecordKind.Outcome }));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = allow.RecordId, After = read.Sequence }));
    }

    /// <summary>
    /// Certifies that an action id filter reads every record of that action, across executions and kinds, in
    /// sequence order, and no record of another action or of none. It combines with the kind filter.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_AnActionIdFilter_ReadsEveryRecordOfThatAction()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var (first, second) = (await LeaseSlotAsync(store, T0), await LeaseSlotAsync(store, T0));
        var epoch = await ((IAgentControlStore)store).ReadControlEpochAsync();
        var action = Guid.NewGuid();
        var allow = Decision(first, epoch) with { ActionId = action };
        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(allow, T0));
        await audit.AppendGovernanceRecordsAsync([AuditRecord() with { ActionId = Guid.NewGuid() }, AuditRecord()], T0);
        var allowed = Assert.Single(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = allow.RecordId }));
        var unknown = OutcomeOf(allowed, GovernanceRecordKind.OutcomeUnknown) with { ActionId = action };
        await audit.AppendGovernanceRecordsAsync([unknown], T0);
        var deny = Decision(second, epoch, GovernanceDecision.Deny) with { ActionId = action };
        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(deny, T0));

        var read = await ListAllAsync(audit, new GovernanceRecordQuery { ActionId = action, Limit = 1 });

        Assert.Equal([allow.RecordId, unknown.RecordId, deny.RecordId], read.Select(r => r.Record.RecordId));
        Assert.Equal(
            [allow.RecordId, deny.RecordId],
            (await ListAllAsync(audit, new GovernanceRecordQuery { ActionId = action, Kind = GovernanceRecordKind.EffectDecision })).Select(r => r.Record.RecordId));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ActionId = Guid.NewGuid() }));
    }

    /// <summary>
    /// Certifies the open dispatches: an Allow decision with no outcome is open, until an Outcome or an
    /// OutcomeUnknown record names it. A Deny is never open. A late Outcome after an OutcomeUnknown is stored
    /// too, so the two coexist and a reader can prefer the known outcome. The execution filter is exact.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_OpenDispatches_AreTheAllowsWithNoOutcome_AndAnUnknownAndAKnownOutcomeCoexist()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var epoch = await ((IAgentControlStore)store).ReadControlEpochAsync();
        var (known, unknown, denied) = (await LeaseSlotAsync(store, T0), await LeaseSlotAsync(store, T0), await LeaseSlotAsync(store, T0));
        await audit.RecordDecisionAsync(Decision(known, epoch), T0);
        await audit.RecordDecisionAsync(Decision(unknown, epoch), T0);
        await audit.RecordDecisionAsync(Decision(denied, epoch, GovernanceDecision.Deny), T0);

        async Task<IReadOnlyList<Guid?>> OpenAsync(JobRecord slot)
            => [.. (await audit.ListOpenDispatchesAsync(slot.JobId, 0, 10)).Select(r => r.Record.ExecutionId)];

        Assert.Equal([known.JobId], await OpenAsync(known));
        Assert.Equal([unknown.JobId], await OpenAsync(unknown));
        Assert.Empty(await OpenAsync(denied));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await audit.ListOpenDispatchesAsync(null, 0, 0));

        var knownDecision = Assert.Single(await audit.ListOpenDispatchesAsync(known.JobId, 0, 10));
        var unknownDecision = Assert.Single(await audit.ListOpenDispatchesAsync(unknown.JobId, 0, 10));
        Assert.Contains(await ListAllOpenAsync(audit), r => r.Record.ExecutionId == known.JobId);
        await audit.AppendGovernanceRecordsAsync([OutcomeOf(knownDecision)], T0);
        await audit.AppendGovernanceRecordsAsync([OutcomeOf(unknownDecision, GovernanceRecordKind.OutcomeUnknown)], T0);

        Assert.Empty(await OpenAsync(known));
        Assert.Empty(await OpenAsync(unknown));
        Assert.DoesNotContain(await ListAllOpenAsync(audit), r => r.Record.ExecutionId == known.JobId || r.Record.ExecutionId == unknown.JobId);

        Assert.Equal([GovernanceWriteResult.Recorded], await audit.AppendGovernanceRecordsAsync([OutcomeOf(unknownDecision)], T0.AddMinutes(1)));
        Assert.Equal(
            [GovernanceRecordKind.EffectDecision, GovernanceRecordKind.OutcomeUnknown, GovernanceRecordKind.Outcome],
            (await ListAllAsync(audit, new GovernanceRecordQuery { ExecutionId = unknown.JobId })).Select(r => r.Record.Kind));
    }

    private static async Task<IReadOnlyList<GovernanceRecordRow>> ListAllOpenAsync(IGovernanceAuditStore audit)
    {
        var rows = new List<GovernanceRecordRow>();
        while (await audit.ListOpenDispatchesAsync(null, rows.Count == 0 ? 0 : rows[^1].Sequence, 50) is { Count: > 0 } page)
        {
            rows.AddRange(page);
        }
        return rows;
    }

    /// <summary>
    /// Certifies that a faulted write leaves nothing: an append with one record whose detail is over
    /// <see cref="StoreBounds.MaxGovernanceDetailBytes"/>, one with a text field longer than
    /// <see cref="StoreBounds.MaxGovernanceTextLength"/>, or one with run attributes and no run, is rejected whole,
    /// and so is an oversized decision and a control whose change record would break a bound. A hold whose actor or
    /// capability is longer than the text bound, or whose reason is more UTF-8 bytes than the detail bound, is
    /// rejected, and so is a release whose actor is too long. A detail, a text field, and a hold at exactly their
    /// bounds are stored whole.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_AFaultedWrite_LeavesNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var max = store.Bounds.MaxGovernanceDetailBytes;
        var slot = await LeaseSlotAsync(store, T0);
        var epoch = await ((IAgentControlStore)store).ReadControlEpochAsync();

        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await audit.AppendGovernanceRecordsAsync(
            [AuditRecord(runId), AuditRecord(runId) with { Detail = BlobContent(max + 1) }, AuditRecord(runId)], T0));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await audit.AppendGovernanceRecordsAsync(
            [AuditRecord(runId), AuditRecord() with { RunAttributes = [new("tenant", "acme")] }], T0));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await audit.RecordDecisionAsync(
            Decision(slot, epoch) with { Detail = BlobContent(max + 1) }, T0));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await audit.RecordDecisionAsync(
            Decision(slot, epoch) with { Attempt = null }, T0));
        var text = store.Bounds.MaxGovernanceTextLength;
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await audit.AppendGovernanceRecordsAsync(
            [AuditRecord(runId), AuditRecord(runId) with { Resource = new string('r', text + 1) }], T0));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await audit.RecordDecisionAsync(
            Decision(slot, epoch) with { Effect = new string('e', text + 1) }, T0));
        var controls = Assert.IsAssignableFrom<IAgentControlStore>(store);
        var longActor = Control(ControlVerb.Disable, "tenant", $"t-{runId:N}") with { Actor = new string('a', text + 1) };
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await controls.ApplyControlAsync(longActor, null, T0));
        Assert.Null(await controls.GetControlAsync(longActor.ControlId));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId }));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));

        var hold = new GovernanceHold { HoldId = Guid.NewGuid(), Scope = new GovernanceHoldScope.Capability("refund"), Actor = "alice", Reason = "incident" };
        foreach (var overBound in new[]
        {
            hold with { Actor = new string('a', text + 1) },
            hold with { Scope = new GovernanceHoldScope.Capability(new string('c', text + 1)) },
            hold with { Reason = new string('r', max + 1) },
            hold with { Reason = new string('\u00e9', max / 2 + 1) },
        })
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(async () => await audit.PlaceGovernanceHoldAsync(overBound, T0));
            Assert.Null(await audit.GetGovernanceHoldAsync(hold.HoldId));
        }
        var atBounds = hold with
        {
            Actor = new string('a', text),
            Scope = new GovernanceHoldScope.Capability(new string('c', text)),
            Reason = new string('r', max),
        };
        Assert.Equal(GovernanceHoldPlaceResult.Placed, await audit.PlaceGovernanceHoldAsync(atBounds, T0));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await audit.ReleaseGovernanceHoldAsync(hold.HoldId, new string('b', text + 1), T0));
        Assert.Equal(new GovernanceHoldRow(atBounds, T0, null, null), await audit.GetGovernanceHoldAsync(hold.HoldId));

        Assert.Equal([GovernanceWriteResult.Recorded], await audit.AppendGovernanceRecordsAsync(
            [AuditRecord(runId) with { Detail = BlobContent(max, seed: 3), Resource = new string('r', text) }], T0));
        var stored = Assert.Single(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId }));
        Assert.Equal(BlobContent(max, seed: 3), stored.Record.Detail);
        Assert.Equal(text, stored.Record.Resource!.Length);
    }

    /// <summary>
    /// Certifies that a decision, an append, and a hold in a caller transaction commit or roll back with it: after
    /// a rollback nothing is stored and the ids are free, and after a commit everything is.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_WritesCommitAndRollBackWithTheCallersTransaction()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var slot = await LeaseSlotAsync(store, T0);
        var epoch = await ((IAgentControlStore)store).ReadControlEpochAsync();
        var runId = Guid.NewGuid();
        var record = AuditRecord(runId);
        var hold = new GovernanceHold { HoldId = Guid.NewGuid(), Scope = new GovernanceHoldScope.Runs(new("tenant", "acme")), Actor = "alice", Reason = "investigation" };

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(Decision(slot, epoch), T0, transaction));
            Assert.Equal([GovernanceWriteResult.Recorded], await audit.AppendGovernanceRecordsAsync([record], T0, transaction));
            Assert.Equal(GovernanceHoldPlaceResult.Placed, await audit.PlaceGovernanceHoldAsync(hold, T0, transaction));
            transaction.Rollback();
        }
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
        Assert.Empty(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId }));
        Assert.Null(await audit.GetGovernanceHoldAsync(hold.HoldId));

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(Decision(slot, epoch), T0, transaction));
            Assert.Equal([GovernanceWriteResult.Recorded], await audit.AppendGovernanceRecordsAsync([record], T0, transaction));
            Assert.Equal(GovernanceHoldPlaceResult.Placed, await audit.PlaceGovernanceHoldAsync(hold, T0, transaction));
            transaction.Commit();
        }
        Assert.Single(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
        Assert.Single(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId }));
        Assert.NotNull(await audit.GetGovernanceHoldAsync(hold.HoldId));
    }

    /// <summary>
    /// Certifies that every control apply and lift writes its ControlChange record in its transaction, with the
    /// epoch it moved to, and that a repeat writes none. An apply with an audit hold places a hold with the
    /// control's id, and its lift releases it. A control on an execution stores the run the caller names for it,
    /// and its records name that run and the execution. A control at any other scope that names a run is rejected
    /// and writes nothing. A rolled-back apply writes neither the record nor the hold.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_AControlChange_IsRecordedWithItsEpoch_AndAQuarantineHoldsUntilItsLift()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var controls = Assert.IsAssignableFrom<IAgentControlStore>(store);
        var runId = Guid.NewGuid();
        var scope = new GovernanceHoldScope.Runs(new RunAttribute(RunAttribute.RunKey, runId.ToString("D")));
        var quarantine = Control(ControlVerb.Quarantine, "run", runId.ToString("D"), ControlScopeKind.Level) with { AuditHold = scope };

        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(quarantine, null, T0));
        Assert.Equal(ControlApplyResult.AlreadyPresent, await controls.ApplyControlAsync(quarantine, null, T0.AddSeconds(1)));
        var appliedAt = (await controls.GetControlAsync(quarantine.ControlId))!.Epoch;
        Assert.Equal(new GovernanceHoldRow(new GovernanceHold { HoldId = quarantine.ControlId, Scope = scope, Actor = "alice", Reason = "incident" }, T0, null, null),
            await audit.GetGovernanceHoldAsync(quarantine.ControlId));

        Assert.Equal(ControlLiftResult.Lifted, await controls.LiftControlAsync(quarantine.ControlId, "bob", null, T0.AddMinutes(1)));
        Assert.Equal(ControlLiftResult.AlreadyLifted, await controls.LiftControlAsync(quarantine.ControlId, "bob", null, T0.AddMinutes(2)));
        Assert.Equal(T0.AddMinutes(1), (await audit.GetGovernanceHoldAsync(quarantine.ControlId))!.ReleasedAt);

        var changes = await ListAllAsync(audit, new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.ControlChange });
        Assert.Equal(
            [("alice", appliedAt, "Applied"), ("bob", appliedAt + 1, "Lifted")],
            changes.Select(c => (c.Record.Actor!, c.Record.ControlEpoch!.Value, c.Record.Outcome!)));
        Assert.All(changes, c => Assert.Equal((quarantine.ControlId, "Quarantine"), (c.Record.RelatedId!.Value, c.Record.ReasonCode!)));
        Assert.Equal(
            [GovernanceRecordIds.Derive(quarantine.ControlId, GovernanceRecordKind.ControlChange, 0), GovernanceRecordIds.Derive(quarantine.ControlId, GovernanceRecordKind.ControlChange, 1)],
            changes.Select(c => c.Record.RecordId));

        var (executionRun, execution) = (Guid.NewGuid(), Guid.NewGuid());
        var onExecution = Control(ControlVerb.Disable, "execution", execution.ToString("D"), ControlScopeKind.Level) with { RunId = executionRun };
        await controls.ApplyControlAsync(onExecution, null, T0);
        var change = Assert.Single(await ListAllAsync(audit, new GovernanceRecordQuery { RunId = executionRun }));
        Assert.Equal((execution, onExecution.ControlId), (change.Record.ExecutionId, change.Record.RelatedId));
        Assert.Equal(executionRun, (await controls.GetControlAsync(onExecution.ControlId))!.RunId);

        var strayRun = Guid.NewGuid();
        foreach (var stray in new[]
        {
            Control(ControlVerb.Disable, "tenant", $"t-{strayRun:N}") with { RunId = strayRun },
            Control(ControlVerb.Disable, "run", Guid.NewGuid().ToString("D"), ControlScopeKind.Level) with { RunId = strayRun },
            Control(ControlVerb.Disable, "execution", execution.ToString("D")) with { RunId = strayRun },
        })
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(async () => await controls.ApplyControlAsync(stray, null, T0));
            Assert.Null(await controls.GetControlAsync(stray.ControlId));
        }
        Assert.Empty(await ListAllAsync(audit, new GovernanceRecordQuery { RunId = strayRun }));

        if (!store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var rolledBack = Control(ControlVerb.Quarantine, "run", runId.ToString("D"), ControlScopeKind.Level) with { AuditHold = scope };
        using (var transaction = BeginTransaction(store))
        {
            await controls.ApplyControlAsync(rolledBack, null, T0, transaction);
            transaction.Rollback();
        }
        Assert.Null(await audit.GetGovernanceHoldAsync(rolledBack.ControlId));
        Assert.Equal(2, (await ListAllAsync(audit, new GovernanceRecordQuery { RunId = runId })).Count);
    }

    /// <summary>Certifies that concurrent writes of one record id store it once: one Recorded, the rest AlreadyRecorded.</summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ConcurrentWritesOfOneRecordId_StoreItOnce()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var record = AuditRecord(Guid.NewGuid());

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            Assert.Single(await audit.AppendGovernanceRecordsAsync([record], T0)))));

        Assert.Equal(1, results.Count(r => r == GovernanceWriteResult.Recorded));
        Assert.Equal(7, results.Count(r => r == GovernanceWriteResult.AlreadyRecorded));
        Assert.Single(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = record.RunId }));
    }
}
