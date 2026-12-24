-- BackWave schema v7 (Oracle dialect). Idempotent: safe to run on every deploy.
-- v6 -> v7: the tables of BackWave Agents. Only new objects, so an N-1 node that neither reads nor writes
-- them keeps working.
--
-- One anonymous PL/SQL block, shaped like v5's:
--   * It returns at once when the schema is already at v7 or later, so an N-1 node that boots after the
--     upgrade never stamps the version back down.
--   * ddl() swallows the "already exists" codes, so a node that lost the race to create an object, or a
--     re-run after a crash, no-ops, and retries ORA-00054, ORA-04021 and ORA-14411 (another session runs
--     DDL on the same object).
--   * The audit trigger and its probe function must compile before the version moves to 7.
--
-- Oracle notes that shape the mapping from the other adapters' v7:
--   * uuid -> RAW(16), bound in Guid.ToByteArray order; a 32-byte address or SHA-256 hash -> RAW(32); other
--     bytes -> BLOB; ticks and other bigints -> NUMBER(19); int -> NUMBER(10). Text is VARCHAR2(n CHAR) at
--     the bound the store validates. A text the store bounds in bytes (a control or hold reason) or does
--     not bound at all (a signal's sender) is a CLOB. The governance text columns are VARCHAR2(1000 CHAR),
--     the widest MaxGovernanceTextLength this adapter accepts. A worker id is VARCHAR2(450 CHAR), as
--     jobs.lease_owner.
--   * Two column names change, because Oracle reserves the word: agent_budgets.mode is budget_mode, and
--     agent_audit.resource is resource_name.
--   * Oracle stores '' as NULL. A NOT NULL text column whose domain admits "" keeps NOT NULL, and the store
--     writes "" as CHR(1) there, as it does for job_tags. A nullable text column whose domain admits "" uses
--     the same encoding, so "" and null stay distinct on read-back.
--   * agent_inboxes has no takes column. Oracle has no shared row lock, so a take is SELECT ... FOR UPDATE
--     of the row, which needs no write.
--   * agent_run_attributes has a run_id column: the run id that a $run row names, which the store parses
--     from the value as it inserts the row, and NULL on every other row. SQL never converts the text to RAW,
--     because the RAW is in Guid.ToByteArray order and not in the order of the text.
--   * agent_control_epoch and agent_audit_horizon are keyed by id NUMBER(1) CHECK (id = 1): 19c has no
--     BOOLEAN column.
--   * The identity columns whose order the store relies on are ORDER, so every node of a RAC cluster draws
--     them in one order. agent_audit.sequence is also NOCACHE, as observer_log_position is, because the
--     audit commit horizon reads it.
--   * Oracle has no partial index. Each index the other adapters filter is a plain composite index here, or
--     an index on an expression that the store's query repeats exactly; each says which. A single-column
--     index over a nullable column omits the NULL keys, so it is partial for free.
--   * Every foreign-key column leads an index, so a delete of a workflows row never locks a whole child
--     table.
--   * The audit commit horizon repeats the v5 objects of the observer log under new names: one horizon row,
--     two epoch tables, the probe function agent_audit_epoch_free, and the statement trigger
--     agent_audit_register.

DECLARE
    deployed NUMBER;
    compiled NUMBER;

    PROCEDURE ddl(statement IN VARCHAR2) IS
    BEGIN
        FOR attempt IN 1 .. 600 LOOP
            BEGIN
                EXECUTE IMMEDIATE statement;
                RETURN;
            EXCEPTION
                WHEN OTHERS THEN
                    -- -955 name already used, -4081 trigger already exists, -1 a seed row is already there.
                    IF SQLCODE IN (-955, -4081, -1) THEN
                        RETURN;
                    -- -54 resource busy, -4021 timeout waiting to lock the table, -14411 concurrent DDL
                    -- on the same object: wait, then try again.
                    ELSIF SQLCODE IN (-54, -4021, -14411) AND attempt < 600 THEN
                        DBMS_SESSION.SLEEP(0.1);
                    ELSE
                        RAISE;
                    END IF;
            END;
        END LOOP;
    END;
BEGIN
    SELECT MAX(version) INTO deployed FROM backwave.schema_version;
    IF deployed >= 7 THEN
        RETURN;
    END IF;

    -- state_blobs: insert-only agent state, keyed by the address the caller computes from the content. A row
    -- lives as long as its workflow row, which the retention sweep deletes with the workflow's last member.
    -- RAWTOHEX, because LENGTH of a RAW counts the characters of its implicit hex text.
    ddl(q'{CREATE TABLE backwave.state_blobs (
        workflow_id RAW(16) NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        address     RAW(32) NOT NULL CHECK (LENGTH(RAWTOHEX(address)) = 64),
        content     BLOB NOT NULL,
        PRIMARY KEY (workflow_id, address)
    )}');

    -- agent_run_attributes: the run index, one row per distinct attribute of a run's workflow, so a
    -- scope-wide action finds every run in a scope. The key and the value compare byte for byte under the
    -- default binary NLS_COMP. A row lives as long as its workflow row.
    ddl(q'{CREATE TABLE backwave.agent_run_attributes (
        key         VARCHAR2(64 CHAR) NOT NULL,
        value       VARCHAR2(128 CHAR) NOT NULL,
        workflow_id RAW(16) NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        run_id      RAW(16) NULL,
        PRIMARY KEY (key, value, workflow_id)
    )}');

    -- The cascade from workflows and the read of one workflow's rows seek by the workflow.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_run_attributes_workflow ON backwave.agent_run_attributes (workflow_id)}');
    -- The workflows of a run, by its parsed id. Nullable single column, so partial for free.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_run_attributes_run ON backwave.agent_run_attributes (run_id)}');

    -- agent_run_continuations: one row per segment a run continued from, naming the segment it continued in.
    -- A segment continues once. A post or a run-scoped budget set that names a continued segment follows
    -- these rows to the run's current segment. A row lives as long as the workflow row of the segment it
    -- continued from.
    ddl(q'{CREATE TABLE backwave.agent_run_continuations (
        workflow_id  RAW(16) NOT NULL PRIMARY KEY REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        continued_in RAW(16) NOT NULL
    )}');

    ddl(q'{CREATE TABLE backwave.agent_runs (
        run_id          RAW(16) NOT NULL PRIMARY KEY,
        segment_id      RAW(16) NOT NULL,
        agent           VARCHAR2(1000 CHAR) NOT NULL,
        version         NUMBER(10) NOT NULL,
        principal       VARCHAR2(1000 CHAR) NULL,
        subject         VARCHAR2(1000 CHAR) NULL,
        parent_run_id   RAW(16) NULL,
        status          NUMBER(10) NOT NULL,
        wait_reason     NUMBER(10) NULL,
        waiting_since   NUMBER(19) NULL,
        attention       NUMBER(1) NOT NULL,
        failure_reason  VARCHAR2(512 CHAR) NULL,
        node_executions NUMBER(10) NOT NULL,
        started_at      NUMBER(19) NOT NULL,
        ended_at        NUMBER(19) NULL,
        dirty_version   NUMBER(19) NOT NULL,
        clean_version   NUMBER(19) NOT NULL,
        refreshed_at    NUMBER(19) NOT NULL,
        stale_from      NUMBER(19) NULL,
        walk_from       RAW(16) NULL
    )}');

    -- The dirty rows and the live clean rows with a stale instant are each an index on expressions that are NULL on
    -- every other row, so the index holds only those rows: the dirty ones in refresh order and the live ones in stale
    -- order, each then in run id order; the store's query repeats the expressions exactly.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_runs_started ON backwave.agent_runs (started_at, run_id)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_runs_status ON backwave.agent_runs (status, started_at, run_id)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_runs_agent ON backwave.agent_runs (agent, started_at, run_id)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_runs_wait ON backwave.agent_runs (wait_reason, started_at, run_id)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_runs_attention ON backwave.agent_runs (attention, started_at, run_id)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_runs_parent ON backwave.agent_runs (parent_run_id, started_at, run_id)}');
    -- A count with attributes probes the summary row of each attribute row's segment.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_runs_segment ON backwave.agent_runs (segment_id)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_runs_dirty ON backwave.agent_runs (
        CASE WHEN dirty_version > clean_version THEN refreshed_at END,
        CASE WHEN dirty_version > clean_version THEN run_id END)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_runs_live ON backwave.agent_runs (
        CASE WHEN ended_at IS NULL AND dirty_version = clean_version AND stale_from IS NOT NULL THEN stale_from END,
        CASE WHEN ended_at IS NULL AND dirty_version = clean_version AND stale_from IS NOT NULL THEN run_id END)}');

    -- The signal inbox. Its instants are UTC ticks (100 ns), not timestamps: a wait counts a signal
    -- received at its deadline and not one received a tick after it.
    --
    -- agent_inboxes: one row per run, keyed by the run id. Every post, decision, hold, denial,
    -- continuation, and run-scoped budget set of the run locks it first, FOR UPDATE, and holds it to the
    -- commit, so none of them locks the workflows row that an append locks. The run of a workflow is the run
    -- id its $run index row names, or the workflow id when it has none. The first take creates the row, and
    -- the retention sweep deletes it once the run has no workflow left.
    ddl(q'{CREATE TABLE backwave.agent_inboxes (
        run_id RAW(16) NOT NULL PRIMARY KEY
    )}');

    -- agent_signals: insert-only signal facts. A claim records the slot, the disposition (0 Consumed,
    -- 1 Denied), and the instant. The dedupe key is unique per run, across every workflow of the run.
    ddl(q'{CREATE TABLE backwave.agent_signals (
        workflow_id  RAW(16) NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        sequence     NUMBER(19) GENERATED ALWAYS AS IDENTITY (ORDER) NOT NULL,
        run_id       RAW(16) NOT NULL,
        signal_id    RAW(16) NOT NULL,
        wait_key     VARCHAR2(128 CHAR) NOT NULL,
        dedupe_key   VARCHAR2(128 CHAR) NOT NULL,
        payload_hash RAW(32) NOT NULL,
        payload      BLOB NOT NULL,
        sender       CLOB NULL,
        received_at  NUMBER(19) NOT NULL,
        expires_at   NUMBER(19) NULL,
        consumed_by  RAW(16) NULL,
        disposition  NUMBER(10) NULL,
        consumed_at  NUMBER(19) NULL,
        PRIMARY KEY (workflow_id, sequence)
    )}');

    ddl(q'{CREATE UNIQUE INDEX backwave.ux_bw_agent_signals_dedupe ON backwave.agent_signals (run_id, dedupe_key)}');

    -- A post counts the run's pending signals against the cap, and an expiry ends them; a continue moves the
    -- pending signals of its old segment, and a decision claims the lowest of them on its wait key. Each
    -- reads only the unconsumed rows that have not expired at its instant, by the end of their life, which
    -- is the largest NUMBER(19) for a signal that never expires. So none reads more rows than the cap,
    -- however many expired signals a segment keeps. The partial index of the other adapters becomes a
    -- composite one led by the run or the segment and consumed_by, then the expression
    -- NVL(expires_at, 9223372036854775807), which the store's query repeats exactly. A decision and a hold
    -- also read the slot's claim through the segment index, by consumed_by.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_signals_pending
        ON backwave.agent_signals (run_id, consumed_by, NVL(expires_at, 9223372036854775807))}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_signals_pending_segment
        ON backwave.agent_signals (workflow_id, consumed_by, NVL(expires_at, 9223372036854775807))}');

    -- A run's signals on a wait key list in sequence order.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_signals_run_key ON backwave.agent_signals (run_id, wait_key, sequence)}');

    -- A denial finds the signal it names.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_signals_signal ON backwave.agent_signals (workflow_id, signal_id)}');

    -- agent_taken_keys: the dedupe keys a slot took, per run, with the wait key and the payload hash of the
    -- signal it took. A post checks them as it checks a taken signal, so a key stays taken after the purge of
    -- the segment that holds its signal. The retention sweep deletes a run's rows with the last workflow that
    -- holds its $run row or one of its signals.
    ddl(q'{CREATE TABLE backwave.agent_taken_keys (
        run_id       RAW(16) NOT NULL,
        dedupe_key   VARCHAR2(128 CHAR) NOT NULL,
        wait_key     VARCHAR2(128 CHAR) NOT NULL,
        payload_hash RAW(32) NOT NULL,
        PRIMARY KEY (run_id, dedupe_key)
    )}');

    -- agent_holds: one row per hold decision, keyed by the deciding slot. The reason is 0 Wait, 1 Paused,
    -- 2 Quarantined, or 3 BudgetExhausted. sequence is the write order.
    ddl(q'{CREATE TABLE backwave.agent_holds (
        workflow_id      RAW(16) NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        deciding_slot_id RAW(16) NOT NULL,
        sequence         NUMBER(19) GENERATED ALWAYS AS IDENTITY (ORDER) NOT NULL,
        successor_job_id RAW(16) NOT NULL,
        reason           NUMBER(10) NOT NULL,
        wait_key         VARCHAR2(128 CHAR) NULL,
        control_id       RAW(16) NULL,
        deadline         NUMBER(19) NULL,
        decided_at       NUMBER(19) NOT NULL,
        PRIMARY KEY (workflow_id, deciding_slot_id)
    )}');

    -- A lift or a release pages the holds of its control by the deciding slot. A plain composite index: it
    -- also holds the rows with no control, which a seek by control never reads.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_holds_control ON backwave.agent_holds (control_id, deciding_slot_id)}');

    -- agent_timeouts: the slots whose wait timed out. A control hold passes the row on to its successor.
    ddl(q'{CREATE TABLE backwave.agent_timeouts (
        workflow_id RAW(16) NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
        slot_id     RAW(16) NOT NULL,
        PRIMARY KEY (workflow_id, slot_id)
    )}');

    -- agent_controls: the operator controls, keyed by the caller's control id. Operator configuration, so no
    -- cascade from workflows. scope_kind is 0 Level or 1 Attribute; verb is 0 Cancel, 1 Quarantine,
    -- 2 Disable, 3 Drain, or 4 Revoke. scope_id is the scope value parsed as an id at the Level kind, which
    -- the cleanup matches against the jobs. audit_hold_kind is 0 Runs, with the audit attribute's key and
    -- value, or 1 Capability, with its name in audit_hold_key. run_id and child_run_id are set only on an
    -- execution-level control. The instants are UTC ticks (100 ns), as in the inbox.
    ddl(q'{CREATE TABLE backwave.agent_controls (
        control_id       RAW(16) NOT NULL PRIMARY KEY,
        scope_kind       NUMBER(10) NOT NULL,
        scope_key        VARCHAR2(1000 CHAR) NOT NULL,
        scope_value      VARCHAR2(1000 CHAR) NOT NULL,
        scope_id         RAW(16) NULL,
        verb             NUMBER(10) NOT NULL,
        capability       VARCHAR2(1000 CHAR) NULL,
        actor            VARCHAR2(1000 CHAR) NOT NULL,
        reason           CLOB NOT NULL,
        audit_hold_kind  NUMBER(10) NULL,
        audit_hold_key   VARCHAR2(1000 CHAR) NULL,
        audit_hold_value VARCHAR2(128 CHAR) NULL,
        run_id           RAW(16) NULL,
        created_at       NUMBER(19) NOT NULL,
        epoch            NUMBER(19) NOT NULL,
        lifted_at        NUMBER(19) NULL,
        lifted_by        VARCHAR2(1000 CHAR) NULL,
        child_run_id     RAW(16) NULL
    )}');

    -- agent_control_epoch: one row. Every apply and lift moves it on by one with an UPDATE that holds the row
    -- to the commit, so control writes take their epochs one at a time.
    ddl(q'{CREATE TABLE backwave.agent_control_epoch (
        id    NUMBER(1) NOT NULL PRIMARY KEY CHECK (id = 1),
        epoch NUMBER(19) NOT NULL
    )}');

    ddl(q'{INSERT INTO backwave.agent_control_epoch (id, epoch)
        SELECT 1, 0 FROM dual WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_control_epoch)}');

    -- The governance audit trail. No table of it has a foreign key to workflows, so deleting a workflow never
    -- deletes a record. The instants are UTC ticks (100 ns), as in the inbox.
    --
    -- agent_audit: insert-only records, keyed by the caller's record id. sequence orders the trail. kind is
    -- 0 RunStarted, 1 EffectDecision, 2 Outcome, 3 OutcomeUnknown, 4 SignalDecision, 5 ControlChange,
    -- 6 BudgetEvent, 7 RerunRequested, 8 RerunResolved, or 9 GrantChange; actor_kind is 0 Operator, 1 Agent,
    -- 2 Application, or 3 System; decision is 0 Allow, 1 Deny, 2 RequireApproval, or 3 Held.
    ddl(q'{CREATE TABLE backwave.agent_audit (
        record_id          RAW(16) NOT NULL PRIMARY KEY,
        sequence           NUMBER(19) GENERATED ALWAYS AS IDENTITY (NOCACHE ORDER) NOT NULL UNIQUE,
        kind               NUMBER(10) NOT NULL,
        recorded_at        NUMBER(19) NOT NULL,
        run_id             RAW(16) NULL,
        segment_id         RAW(16) NULL,
        execution_id       RAW(16) NULL,
        attempt            NUMBER(10) NULL,
        action_id          RAW(16) NULL,
        related_id         RAW(16) NULL,
        actor_kind         NUMBER(10) NULL,
        actor              VARCHAR2(1000 CHAR) NULL,
        subject            VARCHAR2(1000 CHAR) NULL,
        agent              VARCHAR2(1000 CHAR) NULL,
        definition_version NUMBER(10) NULL,
        deployment         VARCHAR2(1000 CHAR) NULL,
        capability         VARCHAR2(1000 CHAR) NULL,
        effect             VARCHAR2(1000 CHAR) NULL,
        resource_name      VARCHAR2(1000 CHAR) NULL,
        approver           VARCHAR2(1000 CHAR) NULL,
        decision           NUMBER(10) NULL,
        outcome            VARCHAR2(1000 CHAR) NULL,
        reason_code        VARCHAR2(1000 CHAR) NULL,
        action_hash        VARCHAR2(1000 CHAR) NULL,
        approval_id        RAW(16) NULL,
        control_epoch      NUMBER(19) NULL,
        detail             BLOB NULL
    )}');

    -- The list filters page by sequence within a run, an execution, or an action. These are plain composite
    -- indexes, which also hold the records that name no run, execution, or action. An open dispatch and the
    -- purge of an approval look a record up by what it names: single nullable columns, partial for free.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_audit_run ON backwave.agent_audit (run_id, sequence)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_audit_execution ON backwave.agent_audit (execution_id, sequence)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_audit_action ON backwave.agent_audit (action_id, sequence)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_audit_related ON backwave.agent_audit (related_id)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_audit_approval ON backwave.agent_audit (approval_id)}');

    -- The open dispatches are allow decisions on effects, which the sweep pages by sequence. A plain
    -- composite index: the query seeks kind = 1 AND decision = 0 and reads on in sequence order.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_audit_open ON backwave.agent_audit (kind, decision, sequence)}');

    -- agent_audit_run_attributes: a run's audit attributes, which outlive its run index rows. The purge
    -- deletes them with the run's last record. A write locks the rows it names, so the purge waits for it.
    ddl(q'{CREATE TABLE backwave.agent_audit_run_attributes (
        run_id RAW(16) NOT NULL,
        key    VARCHAR2(64 CHAR) NOT NULL,
        value  VARCHAR2(128 CHAR) NOT NULL,
        PRIMARY KEY (run_id, key, value)
    )}');

    -- agent_audit_approvals: one row per approval a decision used, with the action it allows. A decision
    -- inserts or locks it, so of two transactions that name one approval for two actions at most one commits.
    -- The purge deletes it with the last record that names it.
    ddl(q'{CREATE TABLE backwave.agent_audit_approvals (
        approval_id RAW(16) NOT NULL PRIMARY KEY,
        action_id   RAW(16) NULL
    )}');

    -- agent_audit_holds: holds that keep records from the purge, keyed by the caller's hold id. scope_kind is
    -- 0 Runs, with the audit attribute's key and value, or 1 Capability, with its name in scope_key.
    ddl(q'{CREATE TABLE backwave.agent_audit_holds (
        hold_id     RAW(16) NOT NULL PRIMARY KEY,
        scope_kind  NUMBER(10) NOT NULL,
        scope_key   VARCHAR2(1000 CHAR) NOT NULL,
        scope_value VARCHAR2(128 CHAR) NULL,
        actor       VARCHAR2(1000 CHAR) NOT NULL,
        reason      CLOB NOT NULL,
        placed_at   NUMBER(19) NOT NULL,
        released_at NUMBER(19) NULL,
        released_by VARCHAR2(1000 CHAR) NULL
    )}');

    -- agent_audit_exporters: one row per exporter, with its cursor and its lease.
    ddl(q'{CREATE TABLE backwave.agent_audit_exporters (
        exporter_id  VARCHAR2(1000 CHAR) NOT NULL PRIMARY KEY,
        cursor_pos   NUMBER(19) NOT NULL,
        lease_owner  VARCHAR2(450 CHAR) NOT NULL,
        lease_expiry NUMBER(19) NOT NULL
    )}');

    -- agent_audit_horizon: the audit commit horizon, built as observer_log_horizon is (v5), on its own row
    -- and its own epoch tables, so neither horizon waits for the other.
    ddl(q'{CREATE TABLE backwave.agent_audit_horizon (
        id            NUMBER(1) NOT NULL PRIMARY KEY CHECK (id = 1),
        epoch         NUMBER(1) NOT NULL,
        candidate_pos NUMBER(19) NULL,
        horizon_pos   NUMBER(19) NOT NULL
    )}');

    ddl(q'{INSERT INTO backwave.agent_audit_horizon (id, epoch, candidate_pos, horizon_pos)
        SELECT 1, 0, NULL, 0 FROM dual WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_audit_horizon)}');

    ddl(q'{CREATE TABLE backwave.agent_audit_epoch_0 (unused NUMBER(1) NULL)}');
    ddl(q'{CREATE TABLE backwave.agent_audit_epoch_1 (unused NUMBER(1) NULL)}');

    -- The probe takes an EXCLUSIVE NOWAIT lock in a savepoint it rolls straight back, so it never waits and
    -- never keeps the lock. It runs SAVEPOINT and ROLLBACK TO, so only PL/SQL can call it, not a query.
    ddl(q'{CREATE FUNCTION backwave.agent_audit_epoch_free(epoch IN NUMBER) RETURN NUMBER IS
        busy EXCEPTION;
        PRAGMA EXCEPTION_INIT(busy, -54);
    BEGIN
        SAVEPOINT epoch_probe;
        IF epoch = 0 THEN
            LOCK TABLE backwave.agent_audit_epoch_0 IN EXCLUSIVE MODE NOWAIT;
        ELSE
            LOCK TABLE backwave.agent_audit_epoch_1 IN EXCLUSIVE MODE NOWAIT;
        END IF;
        ROLLBACK TO epoch_probe;
        RETURN 1;
    EXCEPTION
        WHEN busy THEN
            RETURN 0;
    END;}');

    -- A writer registers with a ROW SHARE lock on its epoch table, which a statement trigger takes before any
    -- row of its statement draws a sequence, and holds it until its transaction ends.
    ddl(q'{CREATE TRIGGER backwave.agent_audit_register
    BEFORE INSERT ON backwave.agent_audit
    DECLARE
        current_epoch NUMBER;
    BEGIN
        BEGIN
            SELECT epoch INTO current_epoch FROM backwave.agent_audit_horizon WHERE id = 1;
        EXCEPTION
            WHEN NO_DATA_FOUND THEN
                RETURN;
        END;
        IF current_epoch = 0 THEN
            LOCK TABLE backwave.agent_audit_epoch_0 IN ROW SHARE MODE;
        ELSE
            LOCK TABLE backwave.agent_audit_epoch_1 IN ROW SHARE MODE;
        END IF;
    END;}');

    -- The budgets. No table of them has a foreign key to workflows: a reservation names its job's workflow,
    -- which may be no workflows row, and the retention sweep deletes a segment's run-scoped budgets and
    -- reservations itself, in the lock order of a settle, since a cascade would take them in the opposite
    -- order. Every write locks the budget rows it touches one row at a time in ascending ordinal budget_key
    -- order, and then the reservation row.
    --
    -- agent_budgets: one row per budget. A budget key is visible ASCII, so the binary compare of the default
    -- NLS_COMP is the ordinal one. budget_mode is 0 Hard or 1 Soft. consumed stops at the largest NUMBER(19).
    -- What is reserved is not stored: it is the sum of the bounds of the budget's Reserved lines, read under
    -- the row's lock. workflow_id names the segment of a run-scoped budget, which a continuation moves to
    -- the new segment.
    ddl(q'{CREATE TABLE backwave.agent_budgets (
        budget_key  VARCHAR2(512 CHAR) NOT NULL PRIMARY KEY,
        budget_mode NUMBER(10) NOT NULL,
        unit        VARCHAR2(64 CHAR) NOT NULL,
        limit_value NUMBER(19) NULL,
        consumed    NUMBER(19) NOT NULL,
        workflow_id RAW(16) NULL
    )}');

    -- A segment's run-scoped budgets. Nullable single column, so partial for free.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_budgets_workflow ON backwave.agent_budgets (workflow_id)}');

    -- agent_budget_reservations: one row per reservation, keyed by the caller's id. reservation_state is
    -- 0 Reserved, 1 Settled, 2 Released, or 3 Reclaimed. sequence is the insert order, which the reclaim takes
    -- oldest first.
    ddl(q'{CREATE TABLE backwave.agent_budget_reservations (
        reservation_id    RAW(16) NOT NULL PRIMARY KEY,
        sequence          NUMBER(19) GENERATED ALWAYS AS IDENTITY (ORDER) NOT NULL,
        workflow_id       RAW(16) NOT NULL,
        job_id            RAW(16) NOT NULL,
        attempt           NUMBER(10) NOT NULL,
        bound             NUMBER(19) NULL,
        reservation_state NUMBER(10) NOT NULL
    )}');

    -- The reclaim walks the Reserved reservations oldest first: a plain composite index, sought at
    -- reservation_state = 0 and read on in sequence order. The sweep finds a segment's reservations.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_budget_reservations_reclaim
        ON backwave.agent_budget_reservations (reservation_state, sequence)}');
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_budget_reservations_workflow
        ON backwave.agent_budget_reservations (workflow_id)}');

    -- agent_budget_reservation_lines: one row per budget a reservation draws on, with the reservation's state,
    -- which every close moves with it.
    ddl(q'{CREATE TABLE backwave.agent_budget_reservation_lines (
        reservation_id    RAW(16) NOT NULL REFERENCES backwave.agent_budget_reservations (reservation_id),
        budget_key        VARCHAR2(512 CHAR) NOT NULL,
        reservation_state NUMBER(10) NOT NULL,
        PRIMARY KEY (reservation_id, budget_key)
    )}');

    -- A reserve sums the bounds of a budget's Reserved lines under the budget's lock.
    ddl(q'{CREATE INDEX backwave.ix_bw_agent_budget_reservation_lines_live
        ON backwave.agent_budget_reservation_lines (budget_key, reservation_state)}');

    -- An invalid trigger would fail every audit insert, so the version must not move past one.
    SELECT COUNT(*) INTO compiled
    FROM all_objects
    WHERE owner = UPPER('backwave')
      AND object_name IN ('AGENT_AUDIT_EPOCH_FREE', 'AGENT_AUDIT_REGISTER')
      AND status = 'VALID';
    IF compiled < 2 THEN
        RAISE_APPLICATION_ERROR(-20292,
            'The audit commit horizon trigger on agent_audit or its probe function is missing or did not compile.');
    END IF;

    -- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by
    -- UPDATE. The guard keeps a later version's stamp in place.
    EXECUTE IMMEDIATE q'{UPDATE backwave.schema_version SET version = 7 WHERE version < 7}';
END;
