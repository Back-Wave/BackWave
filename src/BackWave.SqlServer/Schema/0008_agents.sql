-- BackWave schema v8 (SQL Server dialect). Idempotent: safe to run on every deploy.
-- v7 -> v8: the tables of BackWave Agents. Only new objects, so an N-1 node that neither reads nor writes
-- them keeps working.
--
-- SQL Server notes that shape the mapping from the other adapters' Agents schema:
--   * uuid -> uniqueidentifier; a 32-byte address or SHA-256 hash -> binary(32), whose type fixes the width;
--     other bytes -> varbinary(max); UTC ticks and other bigints stay bigint.
--   * Every text column that is a key or that a query compares is bounded and COLLATE
--     Latin1_General_100_BIN2, so it compares by code point (tenant=Acme and tenant=acme are two scopes), and
--     every one of them has the same collation, so two of them compare without a collation conflict. Free
--     text that is never compared is nvarchar(max). A budget key and unit are visible ASCII, so they are
--     varchar BIN2, whose byte order is the ordinal order the budget locks follow.
--   * A BIN2 comparison still ignores trailing spaces, as every SQL Server string comparison does, so a
--     query that must tell 'a' from 'a ' also compares DATALENGTH. For the same reason every caller-chosen
--     text column in a primary key or a unique index has its length in bytes, <column>_bytes, persisted
--     right after it in that key, so 'a' and 'a ' are two keys. A budget key is visible ASCII and needs none.
--   * The governance text columns that a query compares are nvarchar(450), so the exporter id and its length
--     fit the 1,700-byte key limit of a nonclustered index. 450 is the widest MaxGovernanceTextLength this
--     adapter can accept.
--   * The names of indexes and constraints leave out the schema name, which the schema rewrite would
--     replace, and every existence check is scoped to its table, so two BackWave schemas in one database
--     never see each other's objects.
--   * A Postgres partial index is a filtered index here. A filter cannot name a computed column, so an
--     index keyed by one filters on a stored column.
--   * The audit commit horizon repeats the v6 objects of the observer log under new names: one horizon row
--     and the application lock resources backwave.agent_audit.0 and .1, which the schema rewrite renames
--     with the schema. No trigger registers a writer: a statement with OUTPUT and no INTO refuses a table
--     with triggers. Every agent_audit insert batch registers itself first, as a transition does.

-- The audit trail's order, drawn as the transition log draws observer_log_position.
IF NOT EXISTS (SELECT 1 FROM sys.sequences
               WHERE name = N'agent_audit_sequence' AND SCHEMA_NAME(schema_id) = N'backwave')
    EXEC('CREATE SEQUENCE backwave.agent_audit_sequence AS bigint START WITH 1 INCREMENT BY 1');

-- state_blobs: insert-only agent state, keyed by the address the caller computes from the content. A row
-- lives as long as its workflow row, which the retention sweep deletes with the workflow's last member.
IF OBJECT_ID(N'backwave.state_blobs', N'U') IS NULL
    CREATE TABLE backwave.state_blobs (
        workflow_id uniqueidentifier NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        address     binary(32) NOT NULL,
        content     varbinary(max) NOT NULL,
        PRIMARY KEY (workflow_id, address)
    );

-- agent_run_attributes: the run index, one row per distinct attribute of a run's workflow, so a scope-wide
-- action finds every run in a scope. A row lives as long as its workflow row. run_id is the run id that a
-- $run row names, parsed from the value only when the value is the lowercase "D" text of an id, as every
-- writer of the row spells it; NULL on every other row.
IF OBJECT_ID(N'backwave.agent_run_attributes', N'U') IS NULL
    CREATE TABLE backwave.agent_run_attributes (
        [key]       nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        key_bytes   AS DATALENGTH([key]) PERSISTED NOT NULL,
        [value]     nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        value_bytes AS DATALENGTH([value]) PERSISTED NOT NULL,
        workflow_id uniqueidentifier NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        run_id      AS CASE
                        WHEN [key] = N'$run' AND DATALENGTH([key]) = 8
                         AND [value] LIKE N'[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]'
                        THEN TRY_CONVERT(uniqueidentifier, [value])
                    END PERSISTED,
        PRIMARY KEY ([key], key_bytes, [value], value_bytes, workflow_id)
    );

-- The cascade from workflows and the read of one workflow's rows seek by the workflow.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_run_attributes_workflow' AND object_id = OBJECT_ID(N'backwave.agent_run_attributes'))
    CREATE INDEX ix_agent_run_attributes_workflow ON backwave.agent_run_attributes (workflow_id);

-- The workflows of a run, by its parsed id.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_run_attributes_run' AND object_id = OBJECT_ID(N'backwave.agent_run_attributes'))
    CREATE INDEX ix_agent_run_attributes_run ON backwave.agent_run_attributes (run_id);

-- agent_run_continuations: one row per segment a run continued from, naming the segment it continued in. A
-- segment continues once. A post or a run-scoped budget set that names a continued segment follows these rows
-- to the run's current segment. A row lives as long as the workflow row of the segment it continued from.
IF OBJECT_ID(N'backwave.agent_run_continuations', N'U') IS NULL
    CREATE TABLE backwave.agent_run_continuations (
        workflow_id  uniqueidentifier NOT NULL PRIMARY KEY
                     REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        continued_in uniqueidentifier NOT NULL
    );

-- The signal inbox. Its instants are UTC ticks (100 ns): a wait counts a signal received at its deadline and
-- not one received a tick after it.
--
-- agent_inboxes: one row per run, keyed by the run id. Every post, decision, hold, denial, continuation, and
-- run-scoped budget set of the run takes it first and holds it to the commit, so none of them locks the
-- workflows row that an append locks. The run of a workflow is the run id its $run index row names, or the
-- workflow id when it has none. The first take creates the row, and the retention sweep deletes it once the
-- run has no workflow left. A take counts in takes, so it writes the row: an exclusive lock to the commit,
-- and under SNAPSHOT an update conflict when another take committed after the snapshot.
IF OBJECT_ID(N'backwave.agent_inboxes', N'U') IS NULL
    CREATE TABLE backwave.agent_inboxes (
        run_id uniqueidentifier NOT NULL PRIMARY KEY,
        takes  bigint NOT NULL DEFAULT 0
    );

-- agent_signals: insert-only signal facts. A claim records the slot, the disposition (0 Consumed,
-- 1 Denied), and the instant. The dedupe key is unique per run, across every workflow of the run. live_until
-- is the end of the signal's life: its expiry, or the largest bigint for a signal that never expires.
IF OBJECT_ID(N'backwave.agent_signals', N'U') IS NULL
    CREATE TABLE backwave.agent_signals (
        workflow_id      uniqueidentifier NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        [sequence]       bigint IDENTITY(1,1) NOT NULL,
        run_id           uniqueidentifier NOT NULL,
        signal_id        uniqueidentifier NOT NULL,
        wait_key         nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        dedupe_key       nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        dedupe_key_bytes AS DATALENGTH(dedupe_key) PERSISTED NOT NULL,
        payload_hash     binary(32) NOT NULL,
        payload          varbinary(max) NOT NULL,
        sender           nvarchar(max) NULL,
        received_at      bigint NOT NULL,
        expires_at       bigint NULL,
        consumed_by      uniqueidentifier NULL,
        disposition      int NULL,
        consumed_at      bigint NULL,
        live_until       AS COALESCE(expires_at, CAST(9223372036854775807 AS bigint)) PERSISTED,
        PRIMARY KEY (workflow_id, [sequence])
    );

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ux_agent_signals_dedupe' AND object_id = OBJECT_ID(N'backwave.agent_signals'))
    CREATE UNIQUE INDEX ux_agent_signals_dedupe ON backwave.agent_signals (run_id, dedupe_key, dedupe_key_bytes);

-- A post counts the run's pending signals against the cap, and an expiry ends them; a continue moves the
-- pending signals of its old segment, and a decision claims the lowest of them on its wait key. Each reads
-- only the unconsumed rows that have not expired at its instant, by live_until, so none reads more rows than
-- the cap, however many expired signals a segment keeps.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_signals_pending' AND object_id = OBJECT_ID(N'backwave.agent_signals'))
    CREATE INDEX ix_agent_signals_pending ON backwave.agent_signals (run_id, live_until) WHERE consumed_by IS NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_signals_pending_segment' AND object_id = OBJECT_ID(N'backwave.agent_signals'))
    CREATE INDEX ix_agent_signals_pending_segment ON backwave.agent_signals (workflow_id, live_until)
        WHERE consumed_by IS NULL;

-- A run's signals on a wait key list in sequence order.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_signals_run_key' AND object_id = OBJECT_ID(N'backwave.agent_signals'))
    CREATE INDEX ix_agent_signals_run_key ON backwave.agent_signals (run_id, wait_key, [sequence]);

-- A decision and a hold read the slot's claim, and a hold passes it on to the successor.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_signals_consumed' AND object_id = OBJECT_ID(N'backwave.agent_signals'))
    CREATE INDEX ix_agent_signals_consumed ON backwave.agent_signals (workflow_id, consumed_by)
        WHERE consumed_by IS NOT NULL;

-- A denial finds the signal it names.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_signals_signal' AND object_id = OBJECT_ID(N'backwave.agent_signals'))
    CREATE INDEX ix_agent_signals_signal ON backwave.agent_signals (workflow_id, signal_id);

-- agent_taken_keys: the dedupe keys a slot took, per run, with the wait key and the payload hash of the
-- signal it took. A post checks them as it checks a taken signal, so a key stays taken after the purge of the
-- segment that holds its signal. The retention sweep deletes a run's rows with the last workflow that holds
-- its $run row or one of its signals.
IF OBJECT_ID(N'backwave.agent_taken_keys', N'U') IS NULL
    CREATE TABLE backwave.agent_taken_keys (
        run_id           uniqueidentifier NOT NULL,
        dedupe_key       nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        dedupe_key_bytes AS DATALENGTH(dedupe_key) PERSISTED NOT NULL,
        wait_key         nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        payload_hash     binary(32) NOT NULL,
        PRIMARY KEY (run_id, dedupe_key, dedupe_key_bytes)
    );

-- agent_holds: one row per hold decision, keyed by the deciding slot. The reason is 0 Wait, 1 Paused,
-- 2 Quarantined, or 3 BudgetExhausted. sequence is the write order.
IF OBJECT_ID(N'backwave.agent_holds', N'U') IS NULL
    CREATE TABLE backwave.agent_holds (
        workflow_id      uniqueidentifier NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        deciding_slot_id uniqueidentifier NOT NULL,
        [sequence]       bigint IDENTITY(1,1) NOT NULL,
        successor_job_id uniqueidentifier NOT NULL,
        reason           int NOT NULL,
        wait_key         nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        control_id       uniqueidentifier NULL,
        deadline         bigint NULL,
        decided_at       bigint NOT NULL,
        PRIMARY KEY (workflow_id, deciding_slot_id)
    );

-- A lift or a release pages the holds of its control by the deciding slot.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_holds_control' AND object_id = OBJECT_ID(N'backwave.agent_holds'))
    CREATE INDEX ix_agent_holds_control ON backwave.agent_holds (control_id, deciding_slot_id)
        WHERE control_id IS NOT NULL;

-- agent_timeouts: the slots whose wait timed out. A control hold passes the row on to its successor.
IF OBJECT_ID(N'backwave.agent_timeouts', N'U') IS NULL
    CREATE TABLE backwave.agent_timeouts (
        workflow_id uniqueidentifier NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        slot_id     uniqueidentifier NOT NULL,
        PRIMARY KEY (workflow_id, slot_id)
    );

-- agent_controls: the operator controls, keyed by the caller's control id. Operator configuration, so no
-- cascade from workflows. scope_kind is 0 Level or 1 Attribute; verb is 0 Cancel, 1 Quarantine, 2 Disable,
-- 3 Drain, or 4 Revoke. scope_id is the scope value parsed as an id at the Level kind, which the cleanup
-- matches against the jobs. audit_hold_kind is 0 Runs, with the audit attribute's key and value, or
-- 1 Capability, with its name in audit_hold_key. run_id and child_run_id are set only on an execution-level
-- control. The instants are UTC ticks (100 ns), as in the inbox.
IF OBJECT_ID(N'backwave.agent_controls', N'U') IS NULL
    CREATE TABLE backwave.agent_controls (
        control_id       uniqueidentifier NOT NULL PRIMARY KEY,
        scope_kind       int NOT NULL,
        scope_key        nvarchar(450) COLLATE Latin1_General_100_BIN2 NOT NULL,
        scope_value      nvarchar(450) COLLATE Latin1_General_100_BIN2 NOT NULL,
        scope_id         uniqueidentifier NULL,
        verb             int NOT NULL,
        capability       nvarchar(450) COLLATE Latin1_General_100_BIN2 NULL,
        actor            nvarchar(max) NOT NULL,
        reason           nvarchar(max) NOT NULL,
        audit_hold_kind  int NULL,
        audit_hold_key   nvarchar(450) COLLATE Latin1_General_100_BIN2 NULL,
        audit_hold_value nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        run_id           uniqueidentifier NULL,
        created_at       bigint NOT NULL,
        epoch            bigint NOT NULL,
        lifted_at        bigint NULL,
        lifted_by        nvarchar(max) NULL,
        child_run_id     uniqueidentifier NULL
    );

-- agent_control_epoch: one row. Every apply and lift moves it on by one with an UPDATE that holds the row to
-- the commit, so control writes take their epochs one at a time.
IF OBJECT_ID(N'backwave.agent_control_epoch', N'U') IS NULL
    CREATE TABLE backwave.agent_control_epoch (
        id    smallint NOT NULL PRIMARY KEY CHECK (id = 1),
        epoch bigint NOT NULL
    );

-- UPDLOCK, HOLDLOCK makes the guard and the insert one step, so two uncoordinated migrations cannot both
-- find the table empty and collide on the key.
INSERT INTO backwave.agent_control_epoch (id, epoch)
SELECT 1, 0
WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_control_epoch WITH (UPDLOCK, HOLDLOCK));

-- The governance audit trail. No table of it has a foreign key to workflows, so deleting a workflow never
-- deletes a record. The instants are UTC ticks (100 ns), as in the inbox.
--
-- agent_audit: insert-only records, keyed by the caller's record id and clustered by sequence, the order of
-- the trail that the export walks. kind is 0 RunStarted, 1 EffectDecision, 2 Outcome, 3 OutcomeUnknown,
-- 4 SignalDecision, 5 ControlChange, 6 BudgetEvent, 7 RerunRequested, 8 RerunResolved, or 9 GrantChange;
-- actor_kind is 0 Operator, 1 Agent, 2 Application, or 3 System; decision is 0 Allow, 1 Deny,
-- 2 RequireApproval, or 3 Held.
IF OBJECT_ID(N'backwave.agent_audit', N'U') IS NULL
    CREATE TABLE backwave.agent_audit (
        record_id          uniqueidentifier NOT NULL PRIMARY KEY NONCLUSTERED,
        [sequence]         bigint NOT NULL DEFAULT (NEXT VALUE FOR backwave.agent_audit_sequence) UNIQUE CLUSTERED,
        kind               int NOT NULL,
        recorded_at        bigint NOT NULL,
        run_id             uniqueidentifier NULL,
        segment_id         uniqueidentifier NULL,
        execution_id       uniqueidentifier NULL,
        attempt            int NULL,
        action_id          uniqueidentifier NULL,
        related_id         uniqueidentifier NULL,
        actor_kind         int NULL,
        actor              nvarchar(max) NULL,
        subject            nvarchar(max) NULL,
        agent              nvarchar(max) NULL,
        definition_version int NULL,
        deployment         nvarchar(max) NULL,
        capability         nvarchar(450) COLLATE Latin1_General_100_BIN2 NULL,
        effect             nvarchar(max) NULL,
        [resource]         nvarchar(max) NULL,
        policy_version     nvarchar(max) NULL,
        decision           int NULL,
        outcome            nvarchar(max) NULL,
        reason_code        nvarchar(max) NULL,
        action_hash        nvarchar(max) NULL,
        approval_id        uniqueidentifier NULL,
        control_epoch      bigint NULL,
        detail             varbinary(max) NULL
    );

-- The list filters page by sequence within a run, an execution, or an action. An open dispatch and the purge
-- of an approval look a record up by what it names.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_audit_run' AND object_id = OBJECT_ID(N'backwave.agent_audit'))
    CREATE INDEX ix_agent_audit_run ON backwave.agent_audit (run_id, [sequence]) WHERE run_id IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_audit_execution' AND object_id = OBJECT_ID(N'backwave.agent_audit'))
    CREATE INDEX ix_agent_audit_execution ON backwave.agent_audit (execution_id, [sequence])
        WHERE execution_id IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_audit_action' AND object_id = OBJECT_ID(N'backwave.agent_audit'))
    CREATE INDEX ix_agent_audit_action ON backwave.agent_audit (action_id, [sequence]) WHERE action_id IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_audit_related' AND object_id = OBJECT_ID(N'backwave.agent_audit'))
    CREATE INDEX ix_agent_audit_related ON backwave.agent_audit (related_id) WHERE related_id IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_audit_approval' AND object_id = OBJECT_ID(N'backwave.agent_audit'))
    CREATE INDEX ix_agent_audit_approval ON backwave.agent_audit (approval_id) WHERE approval_id IS NOT NULL;

-- The open dispatches are allow decisions on effects, which the sweep pages by sequence.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_audit_open' AND object_id = OBJECT_ID(N'backwave.agent_audit'))
    CREATE INDEX ix_agent_audit_open ON backwave.agent_audit ([sequence]) WHERE kind = 1 AND decision = 0;

-- agent_audit_run_attributes: a run's audit attributes, which outlive its run index rows. The purge deletes
-- them with the run's last record. A write locks the rows it names, so the purge waits for it.
IF OBJECT_ID(N'backwave.agent_audit_run_attributes', N'U') IS NULL
    CREATE TABLE backwave.agent_audit_run_attributes (
        run_id      uniqueidentifier NOT NULL,
        [key]       nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        key_bytes   AS DATALENGTH([key]) PERSISTED NOT NULL,
        [value]     nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        value_bytes AS DATALENGTH([value]) PERSISTED NOT NULL,
        PRIMARY KEY (run_id, [key], key_bytes, [value], value_bytes)
    );

-- agent_audit_approvals: one row per approval a decision used, with the action it allows. A decision inserts
-- or locks it, so of two transactions that name one approval for two actions at most one commits. The purge
-- deletes it with the last record that names it.
IF OBJECT_ID(N'backwave.agent_audit_approvals', N'U') IS NULL
    CREATE TABLE backwave.agent_audit_approvals (
        approval_id uniqueidentifier NOT NULL PRIMARY KEY,
        action_id   uniqueidentifier NULL
    );

-- agent_audit_holds: holds that keep records from the purge, keyed by the caller's hold id. scope_kind is
-- 0 Runs, with the audit attribute's key and value, or 1 Capability, with its name in scope_key.
IF OBJECT_ID(N'backwave.agent_audit_holds', N'U') IS NULL
    CREATE TABLE backwave.agent_audit_holds (
        hold_id     uniqueidentifier NOT NULL PRIMARY KEY,
        scope_kind  int NOT NULL,
        scope_key   nvarchar(450) COLLATE Latin1_General_100_BIN2 NOT NULL,
        scope_value nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        actor       nvarchar(max) NOT NULL,
        reason      nvarchar(max) NOT NULL,
        placed_at   bigint NOT NULL,
        released_at bigint NULL,
        released_by nvarchar(max) NULL
    );

-- agent_audit_exporters: one row per exporter, with its cursor and its lease. lease_owner is a worker id, as
-- wide as jobs.lease_owner. The key is 904 bytes at most, over the 900-byte limit of a clustered index, so the
-- table is a heap with a nonclustered key; it holds one row per exporter.
IF OBJECT_ID(N'backwave.agent_audit_exporters', N'U') IS NULL
    CREATE TABLE backwave.agent_audit_exporters (
        exporter_id       nvarchar(450) COLLATE Latin1_General_100_BIN2 NOT NULL,
        exporter_id_bytes AS DATALENGTH(exporter_id) PERSISTED NOT NULL,
        cursor_pos        bigint NOT NULL,
        lease_owner       nvarchar(450) COLLATE Latin1_General_100_BIN2 NOT NULL,
        lease_expiry      bigint NOT NULL,
        PRIMARY KEY NONCLUSTERED (exporter_id, exporter_id_bytes)
    );

-- agent_audit_horizon: the audit commit horizon, built as observer_log_horizon is (v6), on its own row and
-- its own application lock resources, so neither horizon waits for the other.
IF OBJECT_ID(N'backwave.agent_audit_horizon', N'U') IS NULL
    CREATE TABLE backwave.agent_audit_horizon (
        id            smallint NOT NULL PRIMARY KEY CHECK (id = 1),
        epoch         smallint NOT NULL,
        candidate_pos bigint NULL,
        horizon_pos   bigint NOT NULL
    );

INSERT INTO backwave.agent_audit_horizon (id, epoch, candidate_pos, horizon_pos)
SELECT 1, 0, NULL, 0
WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_audit_horizon WITH (UPDLOCK, HOLDLOCK));

-- The budgets. No table of them has a foreign key to workflows: a reservation names its job's workflow,
-- which may be no workflows row, and the retention sweep deletes a segment's run-scoped budgets and
-- reservations itself, in the lock order of a settle, since a cascade would take them in the opposite order.
-- Every write locks the budget rows it touches one row at a time in ascending budget_key order, and then the
-- reservation row.
--
-- agent_budgets: one row per budget. mode is 0 Hard or 1 Soft. consumed stops at the largest bigint. What is
-- reserved is not stored: it is the sum of the bounds of the budget's Reserved lines, read under the row's
-- lock. workflow_id names the segment of a run-scoped budget, which a continuation moves to the new segment.
IF OBJECT_ID(N'backwave.agent_budgets', N'U') IS NULL
    CREATE TABLE backwave.agent_budgets (
        budget_key  varchar(512) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
        mode        int NOT NULL,
        unit        varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        limit_value bigint NULL,
        consumed    bigint NOT NULL,
        workflow_id uniqueidentifier NULL
    );

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_budgets_workflow' AND object_id = OBJECT_ID(N'backwave.agent_budgets'))
    CREATE INDEX ix_agent_budgets_workflow ON backwave.agent_budgets (workflow_id) WHERE workflow_id IS NOT NULL;

-- agent_budget_reservations: one row per reservation, keyed by the caller's id. reservation_state is
-- 0 Reserved, 1 Settled, 2 Released, or 3 Reclaimed. sequence is the insert order, which the reclaim takes
-- oldest first.
IF OBJECT_ID(N'backwave.agent_budget_reservations', N'U') IS NULL
    CREATE TABLE backwave.agent_budget_reservations (
        reservation_id    uniqueidentifier NOT NULL PRIMARY KEY,
        [sequence]        bigint IDENTITY(1,1) NOT NULL,
        workflow_id       uniqueidentifier NOT NULL,
        job_id            uniqueidentifier NOT NULL,
        attempt           int NOT NULL,
        bound             bigint NULL,
        reservation_state int NOT NULL
    );

-- The reclaim walks the Reserved reservations oldest first, and the sweep finds a segment's.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_budget_reservations_reclaim'
                 AND object_id = OBJECT_ID(N'backwave.agent_budget_reservations'))
    CREATE INDEX ix_agent_budget_reservations_reclaim ON backwave.agent_budget_reservations ([sequence])
        WHERE reservation_state = 0;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_budget_reservations_workflow'
                 AND object_id = OBJECT_ID(N'backwave.agent_budget_reservations'))
    CREATE INDEX ix_agent_budget_reservations_workflow ON backwave.agent_budget_reservations (workflow_id);

-- agent_budget_reservation_lines: one row per budget a reservation draws on, with the reservation's state,
-- which every close moves with it.
IF OBJECT_ID(N'backwave.agent_budget_reservation_lines', N'U') IS NULL
    CREATE TABLE backwave.agent_budget_reservation_lines (
        reservation_id    uniqueidentifier NOT NULL
                          REFERENCES backwave.agent_budget_reservations (reservation_id),
        budget_key        varchar(512) COLLATE Latin1_General_100_BIN2 NOT NULL,
        reservation_state int NOT NULL,
        PRIMARY KEY (reservation_id, budget_key)
    );

-- A reserve sums the bounds of a budget's Reserved lines under the budget's lock.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_budget_reservation_lines_live'
                 AND object_id = OBJECT_ID(N'backwave.agent_budget_reservation_lines'))
    CREATE INDEX ix_agent_budget_reservation_lines_live
        ON backwave.agent_budget_reservation_lines (budget_key, reservation_state);

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE. The
-- guard keeps a later version's stamp in place.
UPDATE backwave.schema_version SET version = 8 WHERE version < 8;
