-- BackWave schema v7 (Postgres dialect). Idempotent: safe to run on every deploy.
-- v6 -> v7: the tables of BackWave Agents. Only new tables, so an N-1 node that neither reads nor writes
-- them keeps working.

-- state_blobs: insert-only agent state, keyed by the address the caller computes from the content. A row
-- lives as long as its workflow row, which the retention sweep deletes with the workflow's last member.
CREATE TABLE IF NOT EXISTS backwave.state_blobs (
    workflow_id uuid NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
    address     bytea NOT NULL CHECK (octet_length(address) = 32),
    content     bytea NOT NULL,
    PRIMARY KEY (workflow_id, address)
);

-- agent_run_attributes: the run index, one row per distinct attribute of a run's workflow, so a scope-wide
-- action finds every run in a scope. The key and the value match byte for byte. A row lives as long as its
-- workflow row.
CREATE TABLE IF NOT EXISTS backwave.agent_run_attributes (
    key         text NOT NULL,
    value       text NOT NULL,
    workflow_id uuid NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
    PRIMARY KEY (key, value, workflow_id)
);

-- The cascade from workflows and the read of one workflow's rows seek by the workflow.
CREATE INDEX IF NOT EXISTS ix_backwave_agent_run_attributes_workflow
    ON backwave.agent_run_attributes (workflow_id);

-- The signal inbox. Its instants are UTC ticks (100 ns), not timestamptz, which keeps only microseconds: a
-- wait counts a signal received at its deadline and not one received a tick after it.
--
-- agent_inboxes: one row per run, keyed by the run id. Every post, decision, hold, and denial of the run
-- takes it first and holds it to the commit, so none of them locks the workflows row that an append locks.
-- The first take creates it, and the retention sweep deletes it once no workflow is left under its id. A
-- take is an upsert that counts in takes, a column outside the key, so it locks the row FOR NO KEY UPDATE.
CREATE TABLE IF NOT EXISTS backwave.agent_inboxes (
    run_id uuid PRIMARY KEY,
    takes  bigint NOT NULL DEFAULT 0
);

-- agent_signals: insert-only signal facts. A claim records the slot, the disposition (0 Consumed, 1 Denied),
-- and the instant. The dedupe key is unique per run, across every workflow of the run.
CREATE TABLE IF NOT EXISTS backwave.agent_signals (
    workflow_id  uuid NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
    sequence     bigint GENERATED ALWAYS AS IDENTITY,
    run_id       uuid NOT NULL,
    signal_id    uuid NOT NULL,
    wait_key     text NOT NULL,
    dedupe_key   text NOT NULL,
    payload_hash bytea NOT NULL,
    payload      bytea NOT NULL,
    sender       text NULL,
    received_at  bigint NOT NULL,
    expires_at   bigint NULL,
    consumed_by  uuid NULL,
    disposition  int NULL,
    consumed_at  bigint NULL,
    PRIMARY KEY (workflow_id, sequence)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_backwave_agent_signals_dedupe
    ON backwave.agent_signals (run_id, dedupe_key);

-- A decision claims the lowest pending sequence on its wait key, and a post counts the run's pending signals
-- against the cap. Both read only unconsumed rows.
CREATE INDEX IF NOT EXISTS ix_backwave_agent_signals_claim
    ON backwave.agent_signals (workflow_id, wait_key, sequence) WHERE consumed_by IS NULL;

CREATE INDEX IF NOT EXISTS ix_backwave_agent_signals_pending
    ON backwave.agent_signals (run_id) WHERE consumed_by IS NULL;

-- agent_holds: one row per hold decision, keyed by the deciding slot. The reason is 0 Wait, 1 Paused,
-- 2 Quarantined, or 3 BudgetExhausted. sequence is the write order.
CREATE TABLE IF NOT EXISTS backwave.agent_holds (
    workflow_id      uuid NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
    deciding_slot_id uuid NOT NULL,
    sequence         bigint GENERATED ALWAYS AS IDENTITY,
    successor_job_id uuid NOT NULL,
    reason           int NOT NULL,
    wait_key         text NULL,
    control_id       uuid NULL,
    deadline         bigint NULL,
    decided_at       bigint NOT NULL,
    PRIMARY KEY (workflow_id, deciding_slot_id)
);

-- A lift or a release pages the holds of its control by the deciding slot.
CREATE INDEX IF NOT EXISTS ix_backwave_agent_holds_control
    ON backwave.agent_holds (control_id, deciding_slot_id) WHERE control_id IS NOT NULL;

-- agent_timeouts: the slots whose wait timed out. A control hold passes the row on to its successor.
CREATE TABLE IF NOT EXISTS backwave.agent_timeouts (
    workflow_id uuid NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
    slot_id     uuid NOT NULL,
    PRIMARY KEY (workflow_id, slot_id)
);

-- agent_controls: the operator controls, keyed by the caller's control id. Operator configuration, so no
-- cascade from workflows. scope_kind is 0 Level or 1 Attribute; verb is 0 Cancel, 1 Quarantine, 2 Disable,
-- 3 Drain, or 4 Revoke. scope_id is the scope value parsed as an id at the Level kind, which the cleanup
-- matches against the jobs. audit_hold_kind is 0 Runs, with the audit attribute's key and value, or
-- 1 Capability, with its name in audit_hold_key. The instants are UTC ticks (100 ns), as in the inbox.
CREATE TABLE IF NOT EXISTS backwave.agent_controls (
    control_id       uuid PRIMARY KEY,
    scope_kind       int NOT NULL,
    scope_key        text NOT NULL,
    scope_value      text NOT NULL,
    scope_id         uuid NULL,
    verb             int NOT NULL,
    capability       text NULL,
    actor            text NOT NULL,
    reason           text NOT NULL,
    audit_hold_kind  int NULL,
    audit_hold_key   text NULL,
    audit_hold_value text NULL,
    run_id           uuid NULL,
    created_at       bigint NOT NULL,
    epoch            bigint NOT NULL,
    lifted_at        bigint NULL,
    lifted_by        text NULL
);

-- agent_control_epoch: one row. Every apply and lift moves it on by one with an UPDATE that holds the row to
-- the commit, so control writes take their epochs one at a time.
CREATE TABLE IF NOT EXISTS backwave.agent_control_epoch (
    one   boolean PRIMARY KEY DEFAULT true CHECK (one),
    epoch bigint NOT NULL
);

INSERT INTO backwave.agent_control_epoch (epoch)
SELECT 0
WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_control_epoch);

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
UPDATE backwave.schema_version SET version = 7;
