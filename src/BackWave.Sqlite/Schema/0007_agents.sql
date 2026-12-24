-- BackWave SQLite schema v7. Idempotent: safe to run on every deploy.
-- v6 -> v7: the tables of BackWave Agents. Only new objects, so an N-1 node that neither reads nor writes
-- them keeps working.
--
-- Ids are TEXT in the canonical lowercase "D" form, instants are INTEGER UTC ticks (100 ns), and an identity
-- is INTEGER PRIMARY KEY AUTOINCREMENT, so a sequence is never handed out twice, even after the rows above it
-- are deleted.

CREATE TABLE IF NOT EXISTS backwave_state_blobs (
    workflow_id TEXT NOT NULL REFERENCES backwave_workflows (workflow_id) ON DELETE CASCADE,
    address     BLOB NOT NULL CHECK (length(address) = 32),
    content     BLOB NOT NULL,
    PRIMARY KEY (workflow_id, address)
);

CREATE TABLE IF NOT EXISTS backwave_agent_run_attributes (
    key         TEXT NOT NULL,
    value       TEXT NOT NULL,
    workflow_id TEXT NOT NULL REFERENCES backwave_workflows (workflow_id) ON DELETE CASCADE,
    PRIMARY KEY (key, value, workflow_id)
);

CREATE INDEX IF NOT EXISTS ix_backwave_agent_run_attributes_workflow
    ON backwave_agent_run_attributes (workflow_id);

CREATE TABLE IF NOT EXISTS backwave_agent_run_continuations (
    workflow_id  TEXT PRIMARY KEY REFERENCES backwave_workflows (workflow_id) ON DELETE CASCADE,
    continued_in TEXT NOT NULL
);

-- agent_signals: disposition is 0 Consumed or 1 Denied.
CREATE TABLE IF NOT EXISTS backwave_agent_signals (
    sequence     INTEGER PRIMARY KEY AUTOINCREMENT,
    workflow_id  TEXT NOT NULL REFERENCES backwave_workflows (workflow_id) ON DELETE CASCADE,
    run_id       TEXT NOT NULL,
    signal_id    TEXT NOT NULL,
    wait_key     TEXT NOT NULL,
    dedupe_key   TEXT NOT NULL,
    payload_hash BLOB NOT NULL,
    payload      BLOB NOT NULL,
    sender       TEXT NULL,
    received_at  INTEGER NOT NULL,
    expires_at   INTEGER NULL,
    consumed_by  TEXT NULL,
    disposition  INTEGER NULL,
    consumed_at  INTEGER NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_backwave_agent_signals_dedupe
    ON backwave_agent_signals (run_id, dedupe_key);

-- A query uses these indexes only when it writes the same expression,
-- COALESCE(expires_at, 9223372036854775807), and the same consumed_by IS NULL term.
CREATE INDEX IF NOT EXISTS ix_backwave_agent_signals_pending
    ON backwave_agent_signals (run_id, COALESCE(expires_at, 9223372036854775807)) WHERE consumed_by IS NULL;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_signals_pending_segment
    ON backwave_agent_signals (workflow_id, COALESCE(expires_at, 9223372036854775807)) WHERE consumed_by IS NULL;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_signals_run_key
    ON backwave_agent_signals (run_id, wait_key, sequence);

CREATE INDEX IF NOT EXISTS ix_backwave_agent_signals_consumed
    ON backwave_agent_signals (workflow_id, consumed_by) WHERE consumed_by IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_signals_signal
    ON backwave_agent_signals (workflow_id, signal_id);

CREATE TABLE IF NOT EXISTS backwave_agent_taken_keys (
    run_id       TEXT NOT NULL,
    dedupe_key   TEXT NOT NULL,
    wait_key     TEXT NOT NULL,
    payload_hash BLOB NOT NULL,
    PRIMARY KEY (run_id, dedupe_key)
);

-- agent_holds: reason is 0 Wait, 1 Paused, 2 Quarantined, or 3 BudgetExhausted.
CREATE TABLE IF NOT EXISTS backwave_agent_holds (
    sequence         INTEGER PRIMARY KEY AUTOINCREMENT,
    workflow_id      TEXT NOT NULL REFERENCES backwave_workflows (workflow_id) ON DELETE CASCADE,
    deciding_slot_id TEXT NOT NULL,
    successor_job_id TEXT NOT NULL,
    reason           INTEGER NOT NULL,
    wait_key         TEXT NULL,
    control_id       TEXT NULL,
    deadline         INTEGER NULL,
    decided_at       INTEGER NOT NULL,
    UNIQUE (workflow_id, deciding_slot_id)
);

CREATE INDEX IF NOT EXISTS ix_backwave_agent_holds_control
    ON backwave_agent_holds (control_id, deciding_slot_id) WHERE control_id IS NOT NULL;

CREATE TABLE IF NOT EXISTS backwave_agent_timeouts (
    workflow_id TEXT NOT NULL REFERENCES backwave_workflows (workflow_id) ON DELETE CASCADE,
    slot_id     TEXT NOT NULL,
    PRIMARY KEY (workflow_id, slot_id)
);

-- agent_controls: scope_kind is 0 Level or 1 Attribute; verb is 0 Cancel, 1 Quarantine, 2 Disable,
-- 3 Drain, or 4 Revoke. audit_hold_kind is 0 Runs, with the audit attribute's key and value, or
-- 1 Capability, with its name in audit_hold_key.
CREATE TABLE IF NOT EXISTS backwave_agent_controls (
    control_id       TEXT PRIMARY KEY,
    scope_kind       INTEGER NOT NULL,
    scope_key        TEXT NOT NULL,
    scope_value      TEXT NOT NULL,
    scope_id         TEXT NULL,
    verb             INTEGER NOT NULL,
    capability       TEXT NULL,
    actor            TEXT NOT NULL,
    reason           TEXT NOT NULL,
    audit_hold_kind  INTEGER NULL,
    audit_hold_key   TEXT NULL,
    audit_hold_value TEXT NULL,
    run_id           TEXT NULL,
    created_at       INTEGER NOT NULL,
    epoch            INTEGER NOT NULL,
    lifted_at        INTEGER NULL,
    lifted_by        TEXT NULL,
    child_run_id     TEXT NULL
);

CREATE TABLE IF NOT EXISTS backwave_agent_control_epoch (
    one   INTEGER PRIMARY KEY CHECK (one = 1),
    epoch INTEGER NOT NULL
);

INSERT INTO backwave_agent_control_epoch (one, epoch)
SELECT 1, 0
WHERE NOT EXISTS (SELECT 1 FROM backwave_agent_control_epoch);

-- agent_audit: kind is 0 RunStarted, 1 EffectDecision, 2 Outcome, 3 OutcomeUnknown,
-- 4 SignalDecision, 5 ControlChange, 6 BudgetEvent, 7 RerunRequested, 8 RerunResolved, or 9 GrantChange;
-- actor_kind is 0 Operator, 1 Agent, 2 Application, or 3 System; decision is 0 Allow, 1 Deny,
-- 2 RequireApproval, or 3 Held.
CREATE TABLE IF NOT EXISTS backwave_agent_audit (
    sequence           INTEGER PRIMARY KEY AUTOINCREMENT,
    record_id          TEXT NOT NULL UNIQUE,
    kind               INTEGER NOT NULL,
    recorded_at        INTEGER NOT NULL,
    run_id             TEXT NULL,
    segment_id         TEXT NULL,
    execution_id       TEXT NULL,
    attempt            INTEGER NULL,
    action_id          TEXT NULL,
    related_id         TEXT NULL,
    actor_kind         INTEGER NULL,
    actor              TEXT NULL,
    subject            TEXT NULL,
    agent              TEXT NULL,
    definition_version INTEGER NULL,
    deployment         TEXT NULL,
    capability         TEXT NULL,
    effect             TEXT NULL,
    resource           TEXT NULL,
    approver           TEXT NULL,
    decision           INTEGER NULL,
    outcome            TEXT NULL,
    reason_code        TEXT NULL,
    action_hash        TEXT NULL,
    approval_id        TEXT NULL,
    control_epoch      INTEGER NULL,
    detail             BLOB NULL
);

CREATE INDEX IF NOT EXISTS ix_backwave_agent_audit_run
    ON backwave_agent_audit (run_id, sequence) WHERE run_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_audit_execution
    ON backwave_agent_audit (execution_id, sequence) WHERE execution_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_audit_action
    ON backwave_agent_audit (action_id, sequence) WHERE action_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_audit_related
    ON backwave_agent_audit (related_id) WHERE related_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_audit_approval
    ON backwave_agent_audit (approval_id) WHERE approval_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_audit_open
    ON backwave_agent_audit (sequence) WHERE kind = 1 AND decision = 0;

CREATE TABLE IF NOT EXISTS backwave_agent_audit_run_attributes (
    run_id TEXT NOT NULL,
    key    TEXT NOT NULL,
    value  TEXT NOT NULL,
    PRIMARY KEY (run_id, key, value)
);

CREATE TABLE IF NOT EXISTS backwave_agent_audit_approvals (
    approval_id TEXT PRIMARY KEY,
    action_id   TEXT NULL
);

-- agent_audit_holds: scope_kind is 0 Runs, with the audit attribute's key and value, or 1 Capability,
-- with its name in scope_key.
CREATE TABLE IF NOT EXISTS backwave_agent_audit_holds (
    hold_id     TEXT PRIMARY KEY,
    scope_kind  INTEGER NOT NULL,
    scope_key   TEXT NOT NULL,
    scope_value TEXT NULL,
    actor       TEXT NOT NULL,
    reason      TEXT NOT NULL,
    placed_at   INTEGER NOT NULL,
    released_at INTEGER NULL,
    released_by TEXT NULL
);

CREATE TABLE IF NOT EXISTS backwave_agent_audit_exporters (
    exporter_id  TEXT PRIMARY KEY,
    cursor_pos   INTEGER NOT NULL,
    lease_owner  TEXT NOT NULL,
    lease_expiry INTEGER NOT NULL
);

-- agent_budgets: mode is 0 Hard or 1 Soft.
CREATE TABLE IF NOT EXISTS backwave_agent_budgets (
    budget_key  TEXT PRIMARY KEY,
    mode        INTEGER NOT NULL,
    unit        TEXT NOT NULL,
    limit_value INTEGER NULL,
    consumed    INTEGER NOT NULL,
    workflow_id TEXT NULL
);

CREATE INDEX IF NOT EXISTS ix_backwave_agent_budgets_workflow
    ON backwave_agent_budgets (workflow_id) WHERE workflow_id IS NOT NULL;

-- agent_budget_reservations: reservation_state is 0 Reserved, 1 Settled, 2 Released, or 3 Reclaimed.
CREATE TABLE IF NOT EXISTS backwave_agent_budget_reservations (
    sequence          INTEGER PRIMARY KEY AUTOINCREMENT,
    reservation_id    TEXT NOT NULL UNIQUE,
    workflow_id       TEXT NOT NULL,
    job_id            TEXT NOT NULL,
    attempt           INTEGER NOT NULL,
    bound             INTEGER NULL,
    reservation_state INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_backwave_agent_budget_reservations_reclaim
    ON backwave_agent_budget_reservations (sequence) WHERE reservation_state = 0;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_budget_reservations_workflow
    ON backwave_agent_budget_reservations (workflow_id);

CREATE TABLE IF NOT EXISTS backwave_agent_budget_reservation_lines (
    reservation_id    TEXT NOT NULL REFERENCES backwave_agent_budget_reservations (reservation_id),
    budget_key        TEXT NOT NULL,
    reservation_state INTEGER NOT NULL,
    PRIMARY KEY (reservation_id, budget_key)
);

CREATE INDEX IF NOT EXISTS ix_backwave_agent_budget_reservation_lines_live
    ON backwave_agent_budget_reservation_lines (budget_key, reservation_state);

CREATE TABLE IF NOT EXISTS backwave_agent_runs (
    run_id          TEXT PRIMARY KEY,
    segment_id      TEXT NOT NULL,
    agent           TEXT NOT NULL,
    version         INTEGER NOT NULL,
    principal       TEXT NULL,
    subject         TEXT NULL,
    parent_run_id   TEXT NULL,
    status          INTEGER NOT NULL,
    wait_reason     INTEGER NULL,
    waiting_since   INTEGER NULL,
    attention       INTEGER NOT NULL,
    failure_reason  TEXT NULL,
    node_executions INTEGER NOT NULL,
    started_at      INTEGER NOT NULL,
    ended_at        INTEGER NULL,
    dirty_version   INTEGER NOT NULL,
    clean_version   INTEGER NOT NULL,
    refreshed_at    INTEGER NOT NULL,
    stale_from      INTEGER NULL,
    walk_from       TEXT NULL
);

CREATE INDEX IF NOT EXISTS ix_backwave_agent_runs_started
    ON backwave_agent_runs (started_at DESC, run_id DESC);

CREATE INDEX IF NOT EXISTS ix_backwave_agent_runs_status
    ON backwave_agent_runs (status, started_at DESC, run_id DESC);

CREATE INDEX IF NOT EXISTS ix_backwave_agent_runs_agent
    ON backwave_agent_runs (agent, started_at DESC, run_id DESC);

CREATE INDEX IF NOT EXISTS ix_backwave_agent_runs_wait
    ON backwave_agent_runs (wait_reason, started_at DESC, run_id DESC) WHERE wait_reason IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_runs_attention
    ON backwave_agent_runs (started_at DESC, run_id DESC) WHERE attention = 1;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_runs_parent
    ON backwave_agent_runs (parent_run_id, started_at DESC, run_id DESC) WHERE parent_run_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_runs_dirty
    ON backwave_agent_runs (refreshed_at, run_id) WHERE dirty_version > clean_version;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_runs_live
    ON backwave_agent_runs (stale_from, run_id)
    WHERE ended_at IS NULL AND dirty_version = clean_version AND stale_from IS NOT NULL;

UPDATE backwave_schema_version SET version = 7 WHERE version < 7;
