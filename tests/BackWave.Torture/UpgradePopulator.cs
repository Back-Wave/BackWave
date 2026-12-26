using BackWave.Storage;

namespace BackWave.Torture;

/// <summary>
/// The GOLDEN-FIXTURE INVENTORY for the in-place upgrade harness (issue 0202 / ADR 0038), materialized
/// as version-aware direct SQL rather than checked-in binary dumps. Given a throwaway database migrated
/// to a prior version N-1, this writes one populated database that covers every interesting shape the
/// upgrade contract must carry across a migration, using ONLY the tables and columns that exist at N-1.
/// The store names the first prior version that gets each gated fixture (IUpgradeStore.FirstVersionWith).
/// The vN+ marks below are the default gates, which the Postgres run uses. SQLite's and Oracle's
/// consolidated v1 has every fixture table, so they get them all from v1. SQL Server's v1 has every
/// fixture table but pumps (v5), and only the SQL Server run fills the observer delivery and pump tables.
/// Only the Postgres run gets the agent run: every other adapter adds its run index and its run summaries
/// in one version, so no prior version of it holds a run without a summary row.
/// The current-build store cannot help here: it speaks only the current schema and fail-stops on any older
/// one, so every fixture row is written with raw parameterized SQL.
///
/// Population inventory (each shape recorded in the journal as an accepted enqueue so the post-upgrade
/// conservation oracle proves it survived the migration — accounted for, none lost, no phantom rows):
///
///   JOB STATES (backwave.jobs)
///     - Scheduled (due in the past)              — live; drains to Succeeded after the upgrade.
///     - Leased mid-flight (lease already lapsed) — the "jobs in flight during upgrade" case; the drain
///                                                  reclaims and completes it.
///     - AwaitingParent (+ gating parent + edge)  — the Continuation latch must still fire post-upgrade.
///     - Dead-lettered (terminal, at the ceiling) — terminal; carried through untouched.
///     - Quarantined (terminal, unroutable wire)  — terminal; the wire is designated-unroutable so the
///                                                  end-state oracle's quarantine check holds.
///     - Succeeded / Cancelled (terminal)         — terminal; Cancelled carries a journal cancel so the
///                                                  cancel-provenance oracle stays satisfied.
///   DEPENDENCY EDGES (backwave.job_parents)      — the AwaitingParent gate.
///   TRANSITION HISTORY (backwave.job_transitions, v4+) — a self-consistent terminal history on each
///                                                  terminal fixture job, so the transition-log oracle
///                                                  has teeth across the migration.
///   RECURRING SCHEDULE (backwave.schedules)      — a cron template, proving the schedule table migrates.
///   QUEUE LIMITS + PAUSE (backwave.queue_limits) — a concurrency-limited queue and (v3+) a paused queue.
///   OPERATOR AUDIT (backwave.operator_audit, v3+)— an append-only audit record.
///   OBSERVER CURSOR (backwave.observers, v5+)    — a registered observer with a non-initial cursor.
///   OBSERVER DELIVERIES (backwave.observer_deliveries/_dead_letters) — a pending delivery and a dead letter.
///   PUMP STATUS (backwave.pumps)                 — a stopped pump's last status row.
///   TAGS (backwave.job_tags, v6+)                — tag rows on a fixture job; the tag-durability oracle
///                                                  confirms they survive the migration.
///   WORKFLOW GRAPH (backwave.workflows/_edges, v7+) — a workflow with members and immutable edges.
///   AGENT TABLES (every agent table, SQL Server v8) - one row in each, on the workflow fixture, so the row
///                                                  count audit sees a row the migration loses there.
///   AGENT RUN (backwave.workflows + agent_run_attributes, Postgres v7) - an agent run of three segments, the
///                                                  newest with no name, and no summary row; the v9 backfill
///                                                  writes its row from its newest named segment, and
///                                                  CheckBackfilledAgentRunAsync reads that row back.
/// </summary>
internal sealed class UpgradePopulator(IUpgradeStore store, KeySpace keys)
{
    private static readonly byte[] Payload = [0x0B, 0xAC, 0x40, 0xAE];

    private const int PostgresVersionThatAddsRunSummaries = 9;

    // The set of fixture job ids the harness must find intact after the upgrade — the conservation
    // baseline. Seeded via the journal too, but tracked here for the optional sabotage deletion.
    public List<Guid> TerminalFixtureJobs { get; } = [];

    // Non-terminal fixtures the store will drive to terminal after the upgrade (claim/expire/latch).
    // Because they are inserted with raw SQL, they carry no birth transition; the store then logs its
    // first transition at ordinal 0 (MAX(ordinal)+1 over an empty log), which would read as an illegal
    // "born Leased/Scheduled-mid-life" to the transition-log oracle. SeedLiveBirthHistoryAsync gives
    // each a minimal legal birth once the log table exists (post-migration), modelling the pre-upgrade
    // history a real job carried. Sound for every prior version, including those the transition fixture skips.
    private readonly List<LiveFixture> _liveFixtures = [];

    private sealed record LiveFixture(Guid JobId, int State, int Attempt);

    private RunSummaryValues? _agentRun;

    private DateTimeOffset? _purgeWalkPosition;

    public async Task PopulateAsync(int priorVersion, Journal journal, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var g0 = keys.GeneralQueues[0];
        var g1 = keys.GeneralQueues[1 % keys.GeneralQueues.Count];

        // --- Live jobs (drain must carry these to a clean terminal state after the upgrade) ---------
        // The scheduled job carries the fixture tags when the prior gets them; its enqueue is journaled once,
        // with those tags, so the tag-durability oracle expects exactly them and never sees a duplicate enqueue.
        var scheduledTags = Has(priorVersion, FixtureFeature.Tags) ? new[] { "hot", "tenant=1" } : null;
        var scheduled = FixtureGuid(1);
        await InsertJobAsync(scheduled, keys.RoutableWires[0], g0, state: 0, dueTime: now.AddSeconds(-5),
            cancellationToken: cancellationToken);
        journal.Record(new JournalEntry
        {
            Client = "fixture", Op = Ops.Enqueue, T0 = now.UtcTicks, T1 = now.UtcTicks,
            JobId = scheduled, Queue = g0, Wire = keys.RoutableWires[0], Result = nameof(EnqueueResult.Ok),
            Tags = scheduledTags,
        });
        _liveFixtures.Add(new LiveFixture(scheduled, State: 0, Attempt: 0));

        var leased = FixtureGuid(2);
        await InsertJobAsync(leased, keys.RoutableWires[1 % keys.RoutableWires.Count], g1, state: 2,
            dueTime: now.AddSeconds(-30), attempt: 1, leaseOwner: "fixture-inflight",
            leaseExpiry: now.AddSeconds(-1), cancellationToken: cancellationToken);
        RecordEnqueue(journal, leased, g1, keys.RoutableWires[1 % keys.RoutableWires.Count], now);
        _liveFixtures.Add(new LiveFixture(leased, State: 2, Attempt: 1));

        // AwaitingParent: a gating parent (Scheduled, routable → drains to Succeeded) unlatches the child.
        var parent = FixtureGuid(3);
        var child = FixtureGuid(4);
        await InsertJobAsync(parent, keys.RoutableWires[0], g0, state: 0, dueTime: now.AddSeconds(-5),
            cancellationToken: cancellationToken);
        await InsertJobAsync(child, keys.RoutableWires[0], g0, state: 1, dueTime: now.AddSeconds(-5),
            parentsRemaining: 1, mode: (int)DependencyMode.OnSuccess, cancellationToken: cancellationToken);
        await store.ExecuteAsync(
            "INSERT INTO backwave.job_parents (parent_id, child_id) VALUES (@p0, @p1)",
            [parent, child], cancellationToken);
        RecordEnqueue(journal, parent, g0, keys.RoutableWires[0], now);
        RecordEnqueue(journal, child, g0, keys.RoutableWires[0], now, parents: [parent], mode: DependencyMode.OnSuccess);
        _liveFixtures.Add(new LiveFixture(parent, State: 0, Attempt: 0));
        _liveFixtures.Add(new LiveFixture(child, State: 1, Attempt: 0));

        // --- Terminal jobs (carried through the upgrade untouched) ----------------------------------
        var succeeded = FixtureGuid(5);
        await InsertJobAsync(succeeded, keys.RoutableWires[0], g0, state: 3, dueTime: now.AddSeconds(-60),
            attempt: 1, terminalAt: now.AddSeconds(-40), terminalCause: "succeeded", cancellationToken: cancellationToken);
        RecordEnqueue(journal, succeeded, g0, keys.RoutableWires[0], now);
        TerminalFixtureJobs.Add(succeeded);
        await InsertTerminalHistoryAsync(priorVersion, succeeded, finalState: 3, attempts: 1, now, cancellationToken);

        var deadLettered = FixtureGuid(6);
        await InsertJobAsync(deadLettered, keys.RoutableWires[0], g1, state: 5, dueTime: now.AddSeconds(-60),
            attempt: 4, terminalAt: now.AddSeconds(-30), terminalCause: "exhausted", cancellationToken: cancellationToken);
        RecordEnqueue(journal, deadLettered, g1, keys.RoutableWires[0], now);
        TerminalFixtureJobs.Add(deadLettered);
        await InsertTerminalHistoryAsync(priorVersion, deadLettered, finalState: 5, attempts: 4, now, cancellationToken);

        var quarantined = FixtureGuid(7);
        await InsertJobAsync(quarantined, keys.UnroutableWires[0], g0, state: 6, dueTime: now.AddSeconds(-60),
            attempt: 1, terminalAt: now.AddSeconds(-30), terminalCause: "unroutable", cancellationToken: cancellationToken);
        RecordEnqueue(journal, quarantined, g0, keys.UnroutableWires[0], now);
        TerminalFixtureJobs.Add(quarantined);
        await InsertTerminalHistoryAsync(priorVersion, quarantined, finalState: 6, attempts: 1, now, cancellationToken);

        var cancelled = FixtureGuid(8);
        await InsertJobAsync(cancelled, keys.RoutableWires[0], g1, state: 4, dueTime: now.AddSeconds(-60),
            terminalAt: now.AddSeconds(-30), terminalCause: "cancelled", cancellationToken: cancellationToken);
        RecordEnqueue(journal, cancelled, g1, keys.RoutableWires[0], now);
        TerminalFixtureJobs.Add(cancelled);
        await InsertTerminalHistoryAsync(priorVersion, cancelled, finalState: 4, attempts: 0, now, cancellationToken);
        // Cancel provenance: an explicit cancel request, so the cancel-provenance oracle is satisfied.
        journal.Record(new JournalEntry
        {
            Client = "fixture", Op = Ops.Cancel, T0 = now.UtcTicks, T1 = now.UtcTicks,
            JobId = cancelled, Result = nameof(CancelResult.CancelledImmediately),
        });

        // --- Schedules, queue limits, pauses, operator audit ----------------------------------------
        await store.ExecuteAsync(
            $"INSERT INTO backwave.schedules (schedule_id, cron, wire_name, payload, queue, {store.Quote("cursor")}) " +
            "VALUES (@p0, @p1, @p2, @p3, @p4, @p5)",
            ["fixture-schedule", "0 * * * * *", keys.RoutableWires[0], Payload, g0, now.AddMinutes(-1)],
            cancellationToken);

        await store.ExecuteAsync(
            "INSERT INTO backwave.queue_limits (queue, max_concurrent) VALUES (@p0, @p1)",
            [keys.ConfigQueues[0], 2], cancellationToken);
        if (Has(priorVersion, FixtureFeature.QueuePauseAndAudit))
        {
            await store.ExecuteAsync(
                "INSERT INTO backwave.queue_limits (queue, max_concurrent, paused) VALUES (@p0, @p1, @p2)",
                [keys.ConfigQueues[1], null, true], cancellationToken);
            await store.ExecuteAsync(
                "INSERT INTO backwave.operator_audit (actor, action, target, recorded_at) VALUES (@p0, @p1, @p2, @p3)",
                ["fixture-operator", 3, keys.ConfigQueues[1], now.AddMinutes(-2)], cancellationToken);
        }

        // --- Observer cursor ------------------------------------------------------------------------
        if (Has(priorVersion, FixtureFeature.Observers))
        {
            await store.ExecuteAsync(
                "INSERT INTO backwave.observers (observer_id, cursor_pos, sub_states) VALUES (@p0, @p1, @p2)",
                ["fixture-observer", 3L, ""], cancellationToken);
        }

        if (Has(priorVersion, FixtureFeature.ObserverDeliveries))
        {
            await store.ExecuteAsync(
                "INSERT INTO backwave.observer_deliveries (observer_id, position, delivery_attempt, resolution, next_attempt_at) " +
                "VALUES (@p0, @p1, @p2, @p3, @p4)",
                ["fixture-observer", 4L, 2, 0, now.AddSeconds(30)], cancellationToken);
            await store.ExecuteAsync(
                "INSERT INTO backwave.observer_dead_letters " +
                "(observer_id, position, job_id, ordinal, state, attempt, delivery_attempts, dead_lettered_at) " +
                "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7)",
                ["fixture-observer", 2L, deadLettered, 2L, 5, 4, 3, now.AddMinutes(-1)], cancellationToken);
        }

        if (Has(priorVersion, FixtureFeature.PumpStatus))
        {
            await store.ExecuteAsync(
                "INSERT INTO backwave.pumps (worker_id, worker_group, state, fault_type, invariant_trigger, reported_at, report_interval_ms) " +
                "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6)",
                ["fixture-pump", "fixture", 4, null, null, now.AddMinutes(-1), 5000], cancellationToken);
        }

        // --- Tags: recorded in the journal so tag-durability proves they survive the migration -------
        if (Has(priorVersion, FixtureFeature.Tags))
        {
            await store.ExecuteAsync(
                $"INSERT INTO backwave.job_tags (job_id, {store.Quote("key")}, {store.Quote("value")}) VALUES (@p0, @p1, @p2)",
                [scheduled, store.StoredTagText(""), "hot"], cancellationToken);
            await store.ExecuteAsync(
                $"INSERT INTO backwave.job_tags (job_id, {store.Quote("key")}, {store.Quote("value")}) VALUES (@p0, @p1, @p2)",
                [scheduled, "tenant", "1"], cancellationToken);
        }

        // --- Workflow graph -------------------------------------------------------------------------
        if (Has(priorVersion, FixtureFeature.Workflows))
        {
            var workflowId = FixtureGuid(20);
            var m1 = FixtureGuid(21);
            var m2 = FixtureGuid(22);
            await store.ExecuteAsync(
                "INSERT INTO backwave.workflows (workflow_id, name, created_at) VALUES (@p0, @p1, @p2)",
                [workflowId, "fixture-workflow", now.AddMinutes(-3)], cancellationToken);
            await InsertJobAsync(m1, keys.RoutableWires[0], g0, state: 3, dueTime: now.AddSeconds(-60),
                attempt: 1, terminalAt: now.AddSeconds(-40), terminalCause: "succeeded", workflowId: workflowId,
                cancellationToken: cancellationToken);
            await InsertJobAsync(m2, keys.RoutableWires[0], g0, state: 0, dueTime: now.AddSeconds(-5),
                workflowId: workflowId, cancellationToken: cancellationToken);
            await store.ExecuteAsync(
                "INSERT INTO backwave.workflow_edges (workflow_id, parent_id, child_id) VALUES (@p0, @p1, @p2)",
                [workflowId, m1, m2], cancellationToken);
            RecordEnqueue(journal, m1, g0, keys.RoutableWires[0], now, workflowId: workflowId);
            RecordEnqueue(journal, m2, g0, keys.RoutableWires[0], now, workflowId: workflowId);
            _liveFixtures.Add(new LiveFixture(m2, State: 0, Attempt: 0));
            TerminalFixtureJobs.Add(m1);
            await InsertTerminalHistoryAsync(priorVersion, m1, finalState: 3, attempts: 1, now, cancellationToken);
        }

        if (Has(priorVersion, FixtureFeature.PurgeWalks))
        {
            var position = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero).AddHours(-2);
            await store.ExecuteAsync(
                $"INSERT INTO backwave.purge_walks (state_class, terminal_at, {store.Quote("sequence")}, latest_cutoff, stalls) " +
                "VALUES (@p0, @p1, @p2, @p3, @p4)",
                [(int)TerminalStateClass.SucceededOrCancelled, position, 7L, position.AddHours(1), 3], cancellationToken);
            _purgeWalkPosition = position;
        }

        if (Has(priorVersion, FixtureFeature.AgentTables))
        {
            await InsertAgentTableRowsAsync(FixtureGuid(20), now, cancellationToken);
        }

        if (Has(priorVersion, FixtureFeature.AgentRun) && priorVersion < PostgresVersionThatAddsRunSummaries)
        {
            var (runId, segment, unnamed) = (FixtureGuid(30), FixtureGuid(31), FixtureGuid(32));
            var nowToTheSecond = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
            foreach (var (workflowId, name, createdAt) in new[]
                     {
                         (runId, "fixture-agent", nowToTheSecond.AddMinutes(-3)), (segment, "fixture-agent", nowToTheSecond.AddMinutes(-2)),
                         (unnamed, (string?)null, nowToTheSecond.AddMinutes(-1)),
                     })
            {
                await store.ExecuteAsync(
                    "INSERT INTO backwave.workflows (workflow_id, name, created_at) VALUES (@p0, @p1, @p2)",
                    [workflowId, name, createdAt], cancellationToken);
                await store.ExecuteAsync(
                    $"INSERT INTO backwave.agent_run_attributes ({store.Quote("key")}, {store.Quote("value")}, workflow_id) VALUES (@p0, @p1, @p2)",
                    [RunAttribute.RunKey, runId.ToString("D"), workflowId], cancellationToken);
            }
            _agentRun = new RunSummaryValues
            {
                RunId = runId, Segment = segment, Agent = "fixture-agent", Version = 0, Status = 0, StartedAt = nowToTheSecond.AddMinutes(-2),
            };
        }
    }

    /// <summary>
    /// Reads back the summary row the migration backfilled for the agent run fixture: dirty at dirty version 1, with
    /// the refresh time <see cref="DateTimeOffset.MinValue"/> and the name, id, and creation time of the run's newest
    /// named segment. Empty when the prior version got no agent run fixture.
    /// </summary>
    public async Task<IReadOnlyList<TortureViolation>> CheckBackfilledAgentRunAsync(IJobStore current, CancellationToken cancellationToken)
    {
        if (_agentRun is not { } expected)
        {
            return [];
        }
        var summaries = (IAgentRunSummaryStore)current;
        var rows = await summaries.ListRunSummariesAsync(new() { Filter = new() { Agent = expected.Agent }, Limit = 10 }, cancellationToken);
        var claimed = await summaries.ClaimDirtyRunSummariesAsync(
            new() { Agents = [expected.Agent], RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue, Limit = 10 },
            DateTimeOffset.UtcNow, cancellationToken);
        if (rows is [{ } row] && row.Summary == expected && row.RefreshedAt == DateTimeOffset.MinValue
            && claimed is [{ } dirty] && dirty == new DirtyRunSummary(expected.RunId, expected.Agent, 1, WalkFrom: null))
        {
            return [];
        }
        return
        [
            new TortureViolation(
                "UpgradeBackfill",
                $"The migration backfilled [{string.Join("; ", rows.Select(r => $"{r.Summary} refreshed {r.RefreshedAt:O}"))}] "
                + $"claimed as [{string.Join("; ", claimed)}] for the agent run fixture; expected {expected} refreshed "
                + $"{DateTimeOffset.MinValue:O}, dirty at version 1 with no walk start."),
        ];
    }

    /// <summary>
    /// Reads back the purge walk fixture: the migration keeps its position and adds no wrap, so the walk reads as not
    /// measured until an upgraded node leads it. Empty when the prior version got no purge walk fixture.
    /// </summary>
    public async Task<IReadOnlyList<TortureViolation>> CheckPurgeWalkAsync(IJobStore current, CancellationToken cancellationToken)
    {
        if (_purgeWalkPosition is not { } position)
        {
            return [];
        }
        var walks = await current.ListPurgeWalksAsync(cancellationToken);
        if (walks is [{ StateClass: TerminalStateClass.SucceededOrCancelled, WrappedCutoff: null } walk] && walk.Position == position)
        {
            return [];
        }
        return
        [
            new TortureViolation(
                "UpgradePurgeWalk",
                $"The migration left [{string.Join("; ", walks)}] for the purge walk fixture; expected one "
                + $"{TerminalStateClass.SucceededOrCancelled} walk at {position:O} with no wrap."),
        ];
    }

    // One row in each agent table, on the workflow fixture. Only the SQL Server run gets it, so the SQL is in its dialect.
    private async Task InsertAgentTableRowsAsync(Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (runId, signalId, slotId, controlId, recordId) = (FixtureGuid(40), FixtureGuid(41), FixtureGuid(42), FixtureGuid(43), FixtureGuid(44));
        var (reservationId, holdId, approvalId) = (FixtureGuid(45), FixtureGuid(46), FixtureGuid(47));
        var at = now.ToUnixTimeMilliseconds();
        var hash = new byte[32];
        string[] rows =
        [
            "INSERT INTO backwave.state_blobs (workflow_id, address, content) VALUES (@p0, @p6, @p7)",
            $"INSERT INTO backwave.agent_run_attributes ([key], [value], workflow_id) VALUES (N'{RunAttribute.RunKey}', @p8, @p0)",
            "INSERT INTO backwave.agent_run_continuations (workflow_id, continued_in) VALUES (@p0, @p1)",
            "INSERT INTO backwave.agent_runs (run_id, segment_id, agent, version, status, attention, node_executions, started_at, "
            + "dirty_version, clean_version, refreshed_at) VALUES (@p1, @p0, N'fixture-agent', 1, 0, 0, 1, @p5, 1, 1, @p5)",
            "INSERT INTO backwave.agent_inboxes (run_id, takes) VALUES (@p1, 1)",
            "INSERT INTO backwave.agent_signals (workflow_id, run_id, signal_id, wait_key, dedupe_key, payload_hash, payload, received_at) "
            + "VALUES (@p0, @p1, @p2, N'fixture-wait', N'fixture-signal', @p6, @p7, @p5)",
            "INSERT INTO backwave.agent_taken_keys (run_id, dedupe_key, wait_key, payload_hash) VALUES (@p1, N'fixture-taken', N'fixture-wait', @p6)",
            "INSERT INTO backwave.agent_holds (workflow_id, deciding_slot_id, successor_job_id, reason, decided_at) VALUES (@p0, @p3, @p3, 0, @p5)",
            "INSERT INTO backwave.agent_timeouts (workflow_id, slot_id) VALUES (@p0, @p3)",
            "INSERT INTO backwave.agent_controls (control_id, scope_kind, scope_key, scope_value, verb, actor, reason, created_at, epoch) "
            + "VALUES (@p4, 0, N'agent', N'fixture-agent', 0, N'fixture-operator', N'fixture', @p5, 1)",
            "INSERT INTO backwave.agent_audit (record_id, kind, recorded_at, run_id) VALUES (@p9, 0, @p5, @p1)",
            "INSERT INTO backwave.agent_audit_run_attributes (run_id, [key], [value]) VALUES (@p1, N'tenant', N'1')",
            "INSERT INTO backwave.agent_audit_approvals (approval_id, action_id) VALUES (@p11, NULL)",
            "INSERT INTO backwave.agent_audit_holds (hold_id, scope_kind, scope_key, actor, reason, placed_at) "
            + "VALUES (@p10, 0, N'agent', N'fixture-operator', N'fixture', @p5)",
            "INSERT INTO backwave.agent_audit_exporters (exporter_id, cursor_pos, lease_owner, lease_expiry) VALUES (N'fixture-exporter', 0, N'fixture', @p5)",
            "INSERT INTO backwave.agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id) VALUES ('fixture-budget', 0, 'tokens', 100, 1, @p0)",
            "INSERT INTO backwave.agent_budget_reservations (reservation_id, workflow_id, job_id, attempt, bound, reservation_state) "
            + "VALUES (@p12, @p0, @p3, 1, 10, 0)",
            "INSERT INTO backwave.agent_budget_reservation_lines (reservation_id, budget_key, reservation_state) VALUES (@p12, 'fixture-budget', 0)",
        ];
        object?[] parameters = [workflowId, runId, signalId, slotId, controlId, at, hash, Payload, runId.ToString("D"), recordId, holdId, approvalId, reservationId];
        foreach (var row in rows)
        {
            await store.ExecuteAsync(row, parameters, cancellationToken);
        }
    }

    // Inserts one job row using only the v1 columns, plus workflow_id for a workflow member.
    private async Task InsertJobAsync(
        Guid jobId, string wire, string queue, int state, DateTimeOffset dueTime, int attempt = 0,
        string? leaseOwner = null, DateTimeOffset? leaseExpiry = null, DateTimeOffset? terminalAt = null,
        string? terminalCause = null, int parentsRemaining = 0, int mode = 0, Guid? workflowId = null,
        CancellationToken cancellationToken = default)
    {
        var columns =
            "job_id, wire_name, payload, queue, state, due_time, attempt, lease_owner, lease_expiry, " +
            $"cancel_requested, terminal_at, terminal_cause, schedule_id, parents_remaining, {store.JobModeColumn}";
        var values = new List<object?>
        {
            jobId, wire, Payload, queue, state, dueTime, attempt, leaseOwner, leaseExpiry,
            false, terminalAt, terminalCause, null, parentsRemaining, mode,
        };
        if (workflowId is not null)
        {
            columns += ", workflow_id";
            values.Add(workflowId);
        }
        var placeholders = string.Join(", ", Enumerable.Range(0, values.Count).Select(i => $"@p{i}"));
        await store.ExecuteAsync(
            $"INSERT INTO backwave.jobs ({columns}) VALUES ({placeholders})", [.. values], cancellationToken);
    }

    // A self-consistent terminal transition history: Scheduled(0) → Leased(1) → <final>. Only when the
    // prior gets the transition log. Ordinals are consecutive from 0 and the tail state matches the row,
    // so the transition-log oracle passes.
    private async Task InsertTerminalHistoryAsync(
        int priorVersion, Guid jobId, int finalState, int attempts, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!Has(priorVersion, FixtureFeature.TransitionLog))
        {
            return;
        }

        var rows = new List<(int Ordinal, int State, int Attempt)> { (0, 0, 0) }; // born Scheduled
        if (finalState == 4)
        {
            rows.Add((1, 4, 0)); // Scheduled → Cancelled (never leased)
        }
        else
        {
            rows.Add((1, 2, Math.Max(1, attempts))); // Scheduled → Leased
            rows.Add((2, finalState, Math.Max(1, attempts))); // Leased → terminal
        }

        foreach (var (ordinal, state, attempt) in rows)
        {
            await InsertTransitionAsync(jobId, ordinal, state, attempt, now.AddSeconds(-50 + ordinal), cancellationToken);
        }
    }

    /// <summary>
    /// Gives every non-terminal fixture a minimal, legal BIRTH transition history, keyed to its current
    /// state, so the store's own subsequent transitions (claim/expire/latch) continue at the right
    /// ordinal and the transition-log oracle reads a legal life. Call this ONCE, after the migration
    /// (the log table always exists then) and before the workload/drain touch any job.
    /// </summary>
    public async Task SeedLiveBirthHistoryAsync(CancellationToken cancellationToken)
    {
        var born = DateTimeOffset.UtcNow.AddSeconds(-45);
        foreach (var fixture in _liveFixtures)
        {
            switch (fixture.State)
            {
                case 0: // Scheduled: born Scheduled; the store's first op (claim) becomes ordinal 1.
                    await InsertTransitionAsync(fixture.JobId, 0, 0, 0, born, cancellationToken);
                    break;
                case 1: // AwaitingParent: born AwaitingParent; the latch's Scheduled becomes ordinal 1.
                    await InsertTransitionAsync(fixture.JobId, 0, 1, 0, born, cancellationToken);
                    break;
                case 2: // Leased mid-flight: Scheduled(0) → Leased(1); the expire's Scheduled becomes ordinal 2.
                    await InsertTransitionAsync(fixture.JobId, 0, 0, 0, born, cancellationToken);
                    await InsertTransitionAsync(fixture.JobId, 1, 2, fixture.Attempt, born.AddSeconds(1), cancellationToken);
                    break;
            }
        }
    }

    private Task InsertTransitionAsync(
        Guid jobId, int ordinal, int state, int attempt, DateTimeOffset recordedAt, CancellationToken cancellationToken)
        => store.InsertTransitionAsync(jobId, ordinal, state, attempt, recordedAt, cancellationToken).AsTask();

    private bool Has(int priorVersion, FixtureFeature feature) => priorVersion >= store.FirstVersionWith(feature);

    private static void RecordEnqueue(
        Journal journal, Guid jobId, string queue, string wire, DateTimeOffset now,
        Guid[]? parents = null, DependencyMode? mode = null, Guid? workflowId = null)
        => journal.Record(new JournalEntry
        {
            Client = "fixture", Op = Ops.Enqueue, T0 = now.UtcTicks, T1 = now.UtcTicks,
            JobId = jobId, Queue = queue, Wire = wire, WorkflowId = workflowId, Result = nameof(EnqueueResult.Ok),
            Parents = parents, Mode = mode?.ToString(),
        });

    // Deterministic per-run fixture ids, disjoint from the KeySpace collision streams the live workload uses.
    private Guid FixtureGuid(int index)
    {
        var bytes = new byte[16];
        var a = SplitMix64.Next(keys.Seed ^ 0xF1C_0000UL ^ ((ulong)index * 0x9E3779B97F4A7C15UL));
        var b = SplitMix64.Next(a);
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 8), a);
        BitConverter.TryWriteBytes(bytes.AsSpan(8, 8), b);
        return new Guid(bytes);
    }
}

/// <summary>A fixture the populator writes only from the prior version the store names for it.</summary>
internal enum FixtureFeature
{
    QueuePauseAndAudit,
    TransitionLog,
    Observers,
    Tags,
    Workflows,
    ObserverDeliveries,
    PumpStatus,
    AgentRun,
    AgentTables,
    PurgeWalks,
}
