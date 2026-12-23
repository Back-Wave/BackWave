-- BackWave schema v8 (Postgres dialect). Idempotent: safe to run on every deploy.
-- v7 -> v8: the run summaries of BackWave Agents. Only new objects, so an N-1 node that neither reads nor
-- writes them keeps working.

DO $$
BEGIN
    IF to_regclass('backwave.agent_runs') IS NULL THEN
        CREATE TABLE backwave.agent_runs (
            run_id          uuid PRIMARY KEY,
            segment_id      uuid NOT NULL,
            agent           text NOT NULL,
            version         int NOT NULL,
            principal       text NULL,
            subject         text NULL,
            parent_run_id   uuid NULL,
            status          int NOT NULL,
            wait_reason     int NULL,
            waiting_since   bigint NULL,
            attention       smallint NOT NULL,
            failure_reason  text NULL,
            node_executions int NOT NULL,
            started_at      bigint NOT NULL,
            ended_at        bigint NULL,
            dirty_version   bigint NOT NULL,
            clean_version   bigint NOT NULL,
            refreshed_at    bigint NOT NULL,
            stale_from      bigint NULL,
            walk_from       uuid NULL
        );

        -- One dirty row per run, from its newest workflow with a name, as the reconcile adds it. A workflow with
        -- no name names no agent, and a run with no named workflow gets no row.
        INSERT INTO backwave.agent_runs (
            run_id, segment_id, agent, version, status, attention, node_executions, started_at,
            dirty_version, clean_version, refreshed_at)
        SELECT DISTINCT ON (a.value)
               a.value::uuid, w.workflow_id, w.name, 0, 0, 0, 0,
               (EXTRACT(EPOCH FROM w.created_at) * 10000000)::bigint + 621355968000000000,
               1, 0, 0
        FROM backwave.agent_run_attributes a
        JOIN backwave.workflows w ON w.workflow_id = a.workflow_id
        WHERE a.key = '$run' AND a.value ~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$' AND w.name <> ''
        ORDER BY a.value, w.created_at DESC, w.workflow_id DESC
        ON CONFLICT DO NOTHING;
    END IF;
END
$$;

CREATE INDEX IF NOT EXISTS ix_agent_runs_started
    ON backwave.agent_runs (started_at DESC, run_id DESC);

CREATE INDEX IF NOT EXISTS ix_agent_runs_status
    ON backwave.agent_runs (status, started_at DESC, run_id DESC);

CREATE INDEX IF NOT EXISTS ix_agent_runs_agent
    ON backwave.agent_runs (agent, started_at DESC, run_id DESC);

CREATE INDEX IF NOT EXISTS ix_agent_runs_wait
    ON backwave.agent_runs (wait_reason, started_at DESC, run_id DESC) WHERE wait_reason IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_agent_runs_attention
    ON backwave.agent_runs (started_at DESC, run_id DESC) WHERE attention = 1;

CREATE INDEX IF NOT EXISTS ix_agent_runs_parent
    ON backwave.agent_runs (parent_run_id, started_at DESC, run_id DESC) WHERE parent_run_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_agent_runs_segment
    ON backwave.agent_runs (segment_id);

CREATE INDEX IF NOT EXISTS ix_agent_runs_dirty
    ON backwave.agent_runs (refreshed_at, run_id) WHERE dirty_version > clean_version;

-- The planner cannot estimate dirty_version = clean_version, so with ended_at IS NULL alone it reads the whole table
-- for a stale group.
CREATE INDEX IF NOT EXISTS ix_agent_runs_live
    ON backwave.agent_runs (stale_from, run_id)
    WHERE ended_at IS NULL AND dirty_version = clean_version AND stale_from IS NOT NULL;

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
UPDATE backwave.schema_version SET version = 8;
