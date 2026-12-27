-- BackWave schema v7 (Postgres dialect). Idempotent: safe to run on every deploy.
-- An index is created only when the catalog lacks it: CREATE INDEX locks the table before it tests IF NOT EXISTS,
-- so a run on a schema that already has the index would wait for live nodes.
-- v6 -> v7: the tables of BackWave Agents. Only new objects, so an N-1 node that neither reads nor writes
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

-- The index names in this script leave out the schema name. An index lives in the schema of its table, and a name
-- that held a long configured schema name would be cut at 63 bytes and collide with another.
--
-- The cascade from workflows and the read of one workflow's rows seek by the workflow.
DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_run_attributes_workflow') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_run_attributes_workflow
            ON backwave.agent_run_attributes (workflow_id);
    END IF;
END
$$;

-- agent_run_continuations: one row per segment a run continued from, naming the segment it continued in. A
-- segment continues once. A post or a run-scoped budget set that names a continued segment follows these rows to
-- the run's current segment. A row lives as long as the workflow row of the segment it continued from.
CREATE TABLE IF NOT EXISTS backwave.agent_run_continuations (
    workflow_id  uuid PRIMARY KEY REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
    continued_in uuid NOT NULL
);

-- The signal inbox. Its instants are UTC ticks (100 ns), not timestamptz, which keeps only microseconds: a
-- wait counts a signal received at its deadline and not one received a tick after it.
--
-- agent_inboxes: one row per run, keyed by the run id. Every post, decision, hold, denial, continuation, and
-- run-scoped budget set of the run takes it first and holds it to the commit, so none of them locks the workflows
-- row that an append locks. The run of a workflow is the run id its $run index row names, or the workflow id
-- when it has none. The first take creates the row, and the retention sweep deletes it once the run has no
-- workflow left. A take is an upsert that counts in takes, a column outside the key, so it locks the row FOR NO
-- KEY UPDATE.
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

DO $$
BEGIN
    IF to_regclass('backwave.ux_agent_signals_dedupe') IS NULL THEN
        CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_signals_dedupe
            ON backwave.agent_signals (run_id, dedupe_key);
    END IF;
END
$$;

-- A post counts the run's pending signals against the cap, and an expiry ends them; a continue moves the pending
-- signals of its old segment, and a decision claims the lowest of them on its wait key. Each reads only the
-- unconsumed rows that have not expired at its instant, by the end of their life, which is the largest bigint for
-- a signal that never expires. So none reads more rows than the cap, however many expired signals a segment keeps.
DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_signals_pending') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_signals_pending
            ON backwave.agent_signals (run_id, (COALESCE(expires_at, 9223372036854775807))) WHERE consumed_by IS NULL;
    END IF;
END
$$;

DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_signals_pending_segment') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_signals_pending_segment
            ON backwave.agent_signals (workflow_id, (COALESCE(expires_at, 9223372036854775807))) WHERE consumed_by IS NULL;
    END IF;
END
$$;

-- A run's signals on a wait key list in sequence order.
DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_signals_run_key') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_signals_run_key
            ON backwave.agent_signals (run_id, wait_key, sequence);
    END IF;
END
$$;

-- A decision and a hold read the slot's claim, and a hold passes it on to the successor.
DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_signals_consumed') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_signals_consumed
            ON backwave.agent_signals (workflow_id, consumed_by) WHERE consumed_by IS NOT NULL;
    END IF;
END
$$;

-- A denial finds the signal it names.
DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_signals_signal') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_signals_signal
            ON backwave.agent_signals (workflow_id, signal_id);
    END IF;
END
$$;

-- agent_taken_keys: the dedupe keys a slot took, per run, with the wait key and the payload hash of the signal it
-- took. A post checks them as it checks a taken signal, so a key stays taken after the purge of the segment that
-- holds its signal. The retention sweep deletes a run's rows with the last workflow that holds its $run row or
-- one of its signals.
CREATE TABLE IF NOT EXISTS backwave.agent_taken_keys (
    run_id       uuid NOT NULL,
    dedupe_key   text NOT NULL,
    wait_key     text NOT NULL,
    payload_hash bytea NOT NULL,
    PRIMARY KEY (run_id, dedupe_key)
);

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
DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_holds_control') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_holds_control
            ON backwave.agent_holds (control_id, deciding_slot_id) WHERE control_id IS NOT NULL;
    END IF;
END
$$;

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
-- 1 Capability, with its name in audit_hold_key. run_id and child_run_id are set only on an execution-level
-- control. The instants are UTC ticks (100 ns), as in the inbox.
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
    lifted_by        text NULL,
    child_run_id     uuid NULL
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

-- The governance audit trail. No table of it has a foreign key to workflows, so deleting a workflow never
-- deletes a record. The instants are UTC ticks (100 ns), as in the inbox.
--
-- agent_audit: insert-only records, keyed by the caller's record id. sequence orders the trail. kind is
-- 0 RunStarted, 1 EffectDecision, 2 Outcome, 3 OutcomeUnknown, 4 SignalDecision, 5 ControlChange,
-- 6 BudgetEvent, 7 RerunRequested, 8 RerunResolved, or 9 GrantChange; actor_kind is 0 Operator, 1 Agent,
-- 2 Application, or 3 System; decision is 0 Allow, 1 Deny, 2 RequireApproval, or 3 Held.
CREATE TABLE IF NOT EXISTS backwave.agent_audit (
    record_id          uuid PRIMARY KEY,
    sequence           bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
    kind               int NOT NULL,
    recorded_at        bigint NOT NULL,
    run_id             uuid NULL,
    segment_id         uuid NULL,
    execution_id       uuid NULL,
    attempt            int NULL,
    action_id          uuid NULL,
    related_id         uuid NULL,
    actor_kind         int NULL,
    actor              text NULL,
    subject            text NULL,
    agent              text NULL,
    definition_version int NULL,
    deployment         text NULL,
    capability         text NULL,
    effect             text NULL,
    resource           text NULL,
    policy_version     text NULL,
    decision           int NULL,
    outcome            text NULL,
    reason_code        text NULL,
    action_hash        text NULL,
    approval_id        uuid NULL,
    control_epoch      bigint NULL,
    detail             bytea NULL
);

-- The list filters page by sequence within a run, an execution, or an action. An open dispatch and the
-- purge of an approval look a record up by what it names.
DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_audit_run') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_audit_run
            ON backwave.agent_audit (run_id, sequence) WHERE run_id IS NOT NULL;
    END IF;
END
$$;

DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_audit_execution') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_audit_execution
            ON backwave.agent_audit (execution_id, sequence) WHERE execution_id IS NOT NULL;
    END IF;
END
$$;

DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_audit_action') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_audit_action
            ON backwave.agent_audit (action_id, sequence) WHERE action_id IS NOT NULL;
    END IF;
END
$$;

DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_audit_related') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_audit_related
            ON backwave.agent_audit (related_id) WHERE related_id IS NOT NULL;
    END IF;
END
$$;

DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_audit_approval') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_audit_approval
            ON backwave.agent_audit (approval_id) WHERE approval_id IS NOT NULL;
    END IF;
END
$$;

-- The open dispatches are allow decisions on effects, which the sweep pages by sequence.
DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_audit_open') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_audit_open
            ON backwave.agent_audit (sequence) WHERE kind = 1 AND decision = 0;
    END IF;
END
$$;

-- agent_audit_run_attributes: a run's audit attributes, which outlive its run index rows. The purge deletes
-- them with the run's last record. A write locks the rows it names, so the purge waits for it.
CREATE TABLE IF NOT EXISTS backwave.agent_audit_run_attributes (
    run_id uuid NOT NULL,
    key    text NOT NULL,
    value  text NOT NULL,
    PRIMARY KEY (run_id, key, value)
);

-- agent_audit_approvals: one row per approval a decision used, with the action it allows. A decision inserts
-- or locks it, so of two transactions that name one approval for two actions at most one commits. The purge
-- deletes it with the last record that names it.
CREATE TABLE IF NOT EXISTS backwave.agent_audit_approvals (
    approval_id uuid PRIMARY KEY,
    action_id   uuid NULL
);

-- agent_audit_holds: holds that keep records from the purge, keyed by the caller's hold id. scope_kind is
-- 0 Runs, with the audit attribute's key and value, or 1 Capability, with its name in scope_key.
CREATE TABLE IF NOT EXISTS backwave.agent_audit_holds (
    hold_id     uuid PRIMARY KEY,
    scope_kind  int NOT NULL,
    scope_key   text NOT NULL,
    scope_value text NULL,
    actor       text NOT NULL,
    reason      text NOT NULL,
    placed_at   bigint NOT NULL,
    released_at bigint NULL,
    released_by text NULL
);

-- agent_audit_exporters: one row per exporter, with its cursor and its lease.
CREATE TABLE IF NOT EXISTS backwave.agent_audit_exporters (
    exporter_id  text PRIMARY KEY,
    cursor_pos   bigint NOT NULL,
    lease_owner  text NOT NULL,
    lease_expiry bigint NOT NULL
);

-- agent_audit_horizon: the audit commit horizon, built as observer_log_horizon is (v5) on its own row and its
-- own advisory lock class, so neither horizon waits for the other.
CREATE TABLE IF NOT EXISTS backwave.agent_audit_horizon (
    id            smallint PRIMARY KEY CHECK (id = 1),
    epoch         smallint NOT NULL,
    candidate_pos bigint NULL,
    horizon_pos   bigint NOT NULL
);

INSERT INTO backwave.agent_audit_horizon (id, epoch, candidate_pos, horizon_pos)
SELECT 1, 0, NULL, 0
WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_audit_horizon);

-- A statement trigger fires before the sequence default of every row in its statement.
CREATE OR REPLACE FUNCTION backwave.agent_audit_register() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
    PERFORM pg_advisory_xact_lock_shared(x'42574130'::int + h.epoch, hashtext('backwave'))
    FROM backwave.agent_audit_horizon h
    WHERE h.id = 1;
    RETURN NULL;
END
$$;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_trigger
                   WHERE tgname = 'agent_audit_register'
                     AND tgrelid = 'backwave.agent_audit'::regclass) THEN
        CREATE TRIGGER agent_audit_register
            BEFORE INSERT ON backwave.agent_audit
            FOR EACH STATEMENT EXECUTE FUNCTION backwave.agent_audit_register();
    END IF;
END
$$;

CREATE OR REPLACE FUNCTION backwave.agent_audit_epoch_free(epoch int) RETURNS boolean
LANGUAGE plpgsql VOLATILE AS $$
BEGIN
    BEGIN
        IF NOT pg_try_advisory_xact_lock(x'42574130'::int + epoch, hashtext('backwave')) THEN
            RETURN false;
        END IF;
        RAISE EXCEPTION USING ERRCODE = 'P0001', MESSAGE = 'agent_audit_epoch_free releases its probe lock';
    EXCEPTION WHEN raise_exception THEN
        RETURN true;
    END;
END
$$;

-- The budgets. No table of them has a foreign key to workflows: a reservation names its job's workflow, which
-- may be no workflows row, and the retention sweep deletes a segment's run-scoped budgets and reservations
-- itself, in the lock order of a settle, since a cascade would take them in the opposite order. Every write
-- locks the budget rows it touches in ascending budget_key order, and then the reservation row.
--
-- agent_budgets: one row per budget. budget_key compares and sorts byte for byte, so the lock order is the
-- ordinal key order. mode is 0 Hard or 1 Soft. consumed stops at the largest bigint. What is reserved is not
-- stored: it is the sum of the bounds of the budget's Reserved lines, read under the row's lock. workflow_id
-- names the segment of a run-scoped budget, which a continuation moves to the new segment.
CREATE TABLE IF NOT EXISTS backwave.agent_budgets (
    budget_key  text COLLATE "C" PRIMARY KEY,
    mode        int NOT NULL,
    unit        text NOT NULL,
    limit_value bigint NULL,
    consumed    bigint NOT NULL,
    workflow_id uuid NULL
);

DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_budgets_workflow') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_budgets_workflow
            ON backwave.agent_budgets (workflow_id) WHERE workflow_id IS NOT NULL;
    END IF;
END
$$;

-- agent_budget_reservations: one row per reservation, keyed by the caller's id. reservation_state is 0 Reserved,
-- 1 Settled, 2 Released, or 3 Reclaimed. sequence is the insert order, which the reclaim takes oldest first.
CREATE TABLE IF NOT EXISTS backwave.agent_budget_reservations (
    reservation_id uuid PRIMARY KEY,
    sequence       bigint GENERATED ALWAYS AS IDENTITY,
    workflow_id    uuid NOT NULL,
    job_id         uuid NOT NULL,
    attempt        int NOT NULL,
    bound          bigint NULL,
    reservation_state int NOT NULL
);

-- The reclaim walks the Reserved reservations oldest first for a dead attempt, and the sweep finds a segment's.
DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_budget_reservations_reclaim') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_budget_reservations_reclaim
            ON backwave.agent_budget_reservations (sequence) WHERE reservation_state = 0;
    END IF;
END
$$;

DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_budget_reservations_workflow') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_budget_reservations_workflow
            ON backwave.agent_budget_reservations (workflow_id);
    END IF;
END
$$;

-- agent_budget_reservation_lines: one row per budget a reservation draws on, with the reservation's state,
-- which every close moves with it.
CREATE TABLE IF NOT EXISTS backwave.agent_budget_reservation_lines (
    reservation_id uuid NOT NULL REFERENCES backwave.agent_budget_reservations (reservation_id),
    budget_key     text COLLATE "C" NOT NULL,
    reservation_state int NOT NULL,
    PRIMARY KEY (reservation_id, budget_key)
);

-- A reserve sums the bounds of a budget's Reserved lines under the budget's lock.
DO $$
BEGIN
    IF to_regclass('backwave.ix_agent_budget_reservation_lines_live') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_agent_budget_reservation_lines_live
            ON backwave.agent_budget_reservation_lines (budget_key, reservation_state);
    END IF;
END
$$;

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
-- The WHERE leaves a later version in place when this script runs on a schema stamped past it.
UPDATE backwave.schema_version SET version = 7 WHERE version < 7;
