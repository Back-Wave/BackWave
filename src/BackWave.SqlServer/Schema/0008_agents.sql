-- BackWave schema v8 (SQL Server dialect). Idempotent: safe to run on every deploy.
-- v7 -> v8: the tables of BackWave Agents. Only new objects, so an N-1 node that neither reads nor writes
-- them keeps working.

-- Every text column that is a key or that a query compares is bounded and COLLATE
-- Latin1_General_100_BIN2, so it compares by code point (tenant=Acme and tenant=acme are two scopes), and
-- every one of them has the same collation, so two of them compare without a collation conflict. Free
-- text that is never compared is nvarchar(max). A budget key and unit are visible ASCII, so they are
-- varchar BIN2, whose byte order is the ordinal order the budget locks follow.
-- A BIN2 comparison still ignores trailing spaces, as every SQL Server string comparison does, so a
-- query that must tell 'a' from 'a ' also compares DATALENGTH. For the same reason every caller-chosen
-- text column in a primary key or a unique index has its length in bytes, <column>_bytes, persisted
-- right after it in that key, so 'a' and 'a ' are two keys. A budget key is visible ASCII and needs none.
-- The governance text columns that a query compares are nvarchar(450), so the exporter id and its length
-- fit the 1,700-byte key limit of a nonclustered index.
-- A filter cannot name a computed column, so an index keyed by one filters on a stored column.

IF NOT EXISTS (SELECT 1 FROM sys.sequences
               WHERE name = N'agent_audit_sequence' AND SCHEMA_NAME(schema_id) = N'backwave')
    EXEC('CREATE SEQUENCE backwave.agent_audit_sequence AS bigint START WITH 1 INCREMENT BY 1');

IF OBJECT_ID(N'backwave.state_blobs', N'U') IS NULL
    CREATE TABLE backwave.state_blobs (
        workflow_id uniqueidentifier NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        address     binary(32) NOT NULL,
        content     varbinary(max) NOT NULL,
        PRIMARY KEY (workflow_id, address)
    );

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

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_run_attributes_workflow' AND object_id = OBJECT_ID(N'backwave.agent_run_attributes'))
    CREATE INDEX ix_agent_run_attributes_workflow ON backwave.agent_run_attributes (workflow_id);

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_run_attributes_run' AND object_id = OBJECT_ID(N'backwave.agent_run_attributes'))
    CREATE INDEX ix_agent_run_attributes_run ON backwave.agent_run_attributes (run_id);

IF OBJECT_ID(N'backwave.agent_run_continuations', N'U') IS NULL
    CREATE TABLE backwave.agent_run_continuations (
        workflow_id  uniqueidentifier NOT NULL PRIMARY KEY
                     REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        continued_in uniqueidentifier NOT NULL
    );

-- A filtered index cannot compare two columns, so dirty is the persisted test the dirty list seeks.
IF OBJECT_ID(N'backwave.agent_runs', N'U') IS NULL
    CREATE TABLE backwave.agent_runs (
        run_id          uniqueidentifier NOT NULL PRIMARY KEY,
        segment_id      uniqueidentifier NOT NULL,
        agent           nvarchar(450) COLLATE Latin1_General_100_BIN2 NOT NULL,
        version         int NOT NULL,
        principal       nvarchar(max) NULL,
        subject         nvarchar(max) NULL,
        parent_run_id   uniqueidentifier NULL,
        status          int NOT NULL,
        wait_reason     int NULL,
        waiting_since   bigint NULL,
        attention       bit NOT NULL,
        failure_reason  nvarchar(max) NULL,
        node_executions int NOT NULL,
        started_at      bigint NOT NULL,
        ended_at        bigint NULL,
        dirty_version   bigint NOT NULL,
        clean_version   bigint NOT NULL,
        refreshed_at    bigint NOT NULL,
        stale_from      bigint NULL,
        walk_from       uniqueidentifier NULL,
        dirty           AS CAST(CASE WHEN dirty_version > clean_version THEN 1 ELSE 0 END AS bit) PERSISTED NOT NULL
    );

-- The nonclustered keys end in the clustered run_id, so the dirty index reads in refresh order and the live index in
-- stale order, each then in run id order.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_runs_started' AND object_id = OBJECT_ID(N'backwave.agent_runs'))
    CREATE INDEX ix_agent_runs_started ON backwave.agent_runs (started_at DESC, run_id DESC);

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_runs_status' AND object_id = OBJECT_ID(N'backwave.agent_runs'))
    CREATE INDEX ix_agent_runs_status ON backwave.agent_runs (status, started_at DESC, run_id DESC);

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_runs_agent' AND object_id = OBJECT_ID(N'backwave.agent_runs'))
    CREATE INDEX ix_agent_runs_agent ON backwave.agent_runs (agent, started_at DESC, run_id DESC);

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_runs_wait' AND object_id = OBJECT_ID(N'backwave.agent_runs'))
    CREATE INDEX ix_agent_runs_wait ON backwave.agent_runs (wait_reason, started_at DESC, run_id DESC)
        WHERE wait_reason IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_runs_attention' AND object_id = OBJECT_ID(N'backwave.agent_runs'))
    CREATE INDEX ix_agent_runs_attention ON backwave.agent_runs (started_at DESC, run_id DESC) WHERE attention = 1;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_runs_parent' AND object_id = OBJECT_ID(N'backwave.agent_runs'))
    CREATE INDEX ix_agent_runs_parent ON backwave.agent_runs (parent_run_id, started_at DESC, run_id DESC)
        WHERE parent_run_id IS NOT NULL;

-- A count with attributes probes the summary row of each attribute row's segment.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_runs_segment' AND object_id = OBJECT_ID(N'backwave.agent_runs'))
    CREATE INDEX ix_agent_runs_segment ON backwave.agent_runs (segment_id);

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_runs_dirty' AND object_id = OBJECT_ID(N'backwave.agent_runs'))
    CREATE INDEX ix_agent_runs_dirty ON backwave.agent_runs (dirty, refreshed_at);

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_runs_live' AND object_id = OBJECT_ID(N'backwave.agent_runs'))
    CREATE INDEX ix_agent_runs_live ON backwave.agent_runs (dirty, stale_from)
        WHERE ended_at IS NULL AND stale_from IS NOT NULL;

-- Every post, decision, hold, denial, continuation, and run-scoped budget set of a run takes its inbox row first
-- and holds it to the commit, so none of them locks the workflows row that an append locks.
-- A take counts in takes, so it writes the row: an exclusive lock to the commit, and under SNAPSHOT an update
-- conflict when another take committed after the snapshot.
IF OBJECT_ID(N'backwave.agent_inboxes', N'U') IS NULL
    CREATE TABLE backwave.agent_inboxes (
        run_id uniqueidentifier NOT NULL PRIMARY KEY,
        takes  bigint NOT NULL DEFAULT 0
    );

-- agent_signals.disposition: 0 Consumed, 1 Denied.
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

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_signals_pending' AND object_id = OBJECT_ID(N'backwave.agent_signals'))
    CREATE INDEX ix_agent_signals_pending ON backwave.agent_signals (run_id, live_until) WHERE consumed_by IS NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_signals_pending_segment' AND object_id = OBJECT_ID(N'backwave.agent_signals'))
    CREATE INDEX ix_agent_signals_pending_segment ON backwave.agent_signals (workflow_id, live_until)
        WHERE consumed_by IS NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_signals_run_key' AND object_id = OBJECT_ID(N'backwave.agent_signals'))
    CREATE INDEX ix_agent_signals_run_key ON backwave.agent_signals (run_id, wait_key, [sequence]);

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_signals_consumed' AND object_id = OBJECT_ID(N'backwave.agent_signals'))
    CREATE INDEX ix_agent_signals_consumed ON backwave.agent_signals (workflow_id, consumed_by)
        WHERE consumed_by IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_signals_signal' AND object_id = OBJECT_ID(N'backwave.agent_signals'))
    CREATE INDEX ix_agent_signals_signal ON backwave.agent_signals (workflow_id, signal_id);

IF OBJECT_ID(N'backwave.agent_taken_keys', N'U') IS NULL
    CREATE TABLE backwave.agent_taken_keys (
        run_id           uniqueidentifier NOT NULL,
        dedupe_key       nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        dedupe_key_bytes AS DATALENGTH(dedupe_key) PERSISTED NOT NULL,
        wait_key         nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        payload_hash     binary(32) NOT NULL,
        PRIMARY KEY (run_id, dedupe_key, dedupe_key_bytes)
    );

-- agent_holds.reason: 0 Wait, 1 Paused, 2 Quarantined, 3 BudgetExhausted.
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

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_holds_control' AND object_id = OBJECT_ID(N'backwave.agent_holds'))
    CREATE INDEX ix_agent_holds_control ON backwave.agent_holds (control_id, deciding_slot_id)
        WHERE control_id IS NOT NULL;

IF OBJECT_ID(N'backwave.agent_timeouts', N'U') IS NULL
    CREATE TABLE backwave.agent_timeouts (
        workflow_id uniqueidentifier NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        slot_id     uniqueidentifier NOT NULL,
        PRIMARY KEY (workflow_id, slot_id)
    );

-- agent_controls.scope_kind: 0 Level, 1 Attribute. verb: 0 Cancel, 1 Quarantine, 2 Disable, 3 Drain, 4 Revoke.
-- audit_hold_kind: 0 Runs, 1 Capability.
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

-- No table of the governance audit trail has a foreign key to workflows, so deleting a workflow never deletes
-- a record.
-- agent_audit.kind: 0 RunStarted, 1 EffectDecision, 2 Outcome, 3 OutcomeUnknown, 4 SignalDecision,
-- 5 ControlChange, 6 BudgetEvent, 7 RerunRequested, 8 RerunResolved, 9 GrantChange. actor_kind: 0 Operator,
-- 1 Agent, 2 Application, 3 System. decision: 0 Allow, 1 Deny, 2 RequireApproval, 3 Held.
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
        approver           nvarchar(max) NULL,
        decision           int NULL,
        outcome            nvarchar(max) NULL,
        reason_code        nvarchar(max) NULL,
        action_hash        nvarchar(max) NULL,
        approval_id        uniqueidentifier NULL,
        control_epoch      bigint NULL,
        detail             varbinary(max) NULL
    );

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

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_audit_open' AND object_id = OBJECT_ID(N'backwave.agent_audit'))
    CREATE INDEX ix_agent_audit_open ON backwave.agent_audit ([sequence]) WHERE kind = 1 AND decision = 0;

IF OBJECT_ID(N'backwave.agent_audit_run_attributes', N'U') IS NULL
    CREATE TABLE backwave.agent_audit_run_attributes (
        run_id      uniqueidentifier NOT NULL,
        [key]       nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        key_bytes   AS DATALENGTH([key]) PERSISTED NOT NULL,
        [value]     nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        value_bytes AS DATALENGTH([value]) PERSISTED NOT NULL,
        PRIMARY KEY (run_id, [key], key_bytes, [value], value_bytes)
    );

IF OBJECT_ID(N'backwave.agent_audit_approvals', N'U') IS NULL
    CREATE TABLE backwave.agent_audit_approvals (
        approval_id uniqueidentifier NOT NULL PRIMARY KEY,
        action_id   uniqueidentifier NULL
    );

-- agent_audit_holds.scope_kind: 0 Runs, 1 Capability.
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

-- The key is 904 bytes at most, over the 900-byte limit of a clustered index, so the table is a heap with a
-- nonclustered key; it holds one row per exporter.
IF OBJECT_ID(N'backwave.agent_audit_exporters', N'U') IS NULL
    CREATE TABLE backwave.agent_audit_exporters (
        exporter_id       nvarchar(450) COLLATE Latin1_General_100_BIN2 NOT NULL,
        exporter_id_bytes AS DATALENGTH(exporter_id) PERSISTED NOT NULL,
        cursor_pos        bigint NOT NULL,
        lease_owner       nvarchar(450) COLLATE Latin1_General_100_BIN2 NOT NULL,
        lease_expiry      bigint NOT NULL,
        PRIMARY KEY NONCLUSTERED (exporter_id, exporter_id_bytes)
    );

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

-- No budget table has a foreign key to workflows: a reservation names its job's workflow, which may have no
-- workflows row, and the retention sweep deletes a segment's run-scoped budgets and reservations itself, in the
-- lock order of a settle, since a cascade would take them in the opposite order.
-- agent_budgets.mode: 0 Hard, 1 Soft.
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

-- agent_budget_reservations.reservation_state: 0 Reserved, 1 Settled, 2 Released, 3 Reclaimed.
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

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_budget_reservations_reclaim'
                 AND object_id = OBJECT_ID(N'backwave.agent_budget_reservations'))
    CREATE INDEX ix_agent_budget_reservations_reclaim ON backwave.agent_budget_reservations ([sequence])
        WHERE reservation_state = 0;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_budget_reservations_workflow'
                 AND object_id = OBJECT_ID(N'backwave.agent_budget_reservations'))
    CREATE INDEX ix_agent_budget_reservations_workflow ON backwave.agent_budget_reservations (workflow_id);

IF OBJECT_ID(N'backwave.agent_budget_reservation_lines', N'U') IS NULL
    CREATE TABLE backwave.agent_budget_reservation_lines (
        reservation_id    uniqueidentifier NOT NULL
                          REFERENCES backwave.agent_budget_reservations (reservation_id),
        budget_key        varchar(512) COLLATE Latin1_General_100_BIN2 NOT NULL,
        reservation_state int NOT NULL,
        PRIMARY KEY (reservation_id, budget_key)
    );

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'ix_agent_budget_reservation_lines_live'
                 AND object_id = OBJECT_ID(N'backwave.agent_budget_reservation_lines'))
    CREATE INDEX ix_agent_budget_reservation_lines_live
        ON backwave.agent_budget_reservation_lines (budget_key, reservation_state);

UPDATE backwave.schema_version SET version = 8 WHERE version < 8;
