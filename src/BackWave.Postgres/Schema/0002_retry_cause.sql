-- BackWave schema v2 (Postgres dialect). Idempotent: safe to run on every deploy.
-- Each index and column is created only when the catalog lacks it: CREATE INDEX and ALTER TABLE lock the table
-- before they test IF NOT EXISTS, so a run on a schema that already has them would wait for live nodes.
-- v1 -> v2: record why a job went back to Scheduled, so a Retrying job is told apart from a new one.

-- retry_cause: why the job most recently went back to Scheduled after an attempt went wrong.
--   1 HandlerFailed (the handler failed and the retry policy scheduled another attempt),
--   2 LeaseExpired (the lease lapsed before the worker reported an outcome), NULL none.
-- A Scheduled job with a cause is Retrying. A requeue clears it; a clean-stop hand-back of the lease
-- leaves it alone, so a deploy never makes a healthy job look like a failing one.
--
-- Nullable with no default, so the ADD is a catalog-only change that rewrites no rows, and an N-1 node
-- that neither reads nor writes the column keeps working. Existing rows read NULL: a job already
-- retrying when the fleet upgrades shows as Retrying from its next failed attempt or expired lease.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute
                   WHERE attrelid = 'backwave.jobs'::regclass AND attname = 'retry_cause' AND NOT attisdropped) THEN
        ALTER TABLE backwave.jobs ADD COLUMN IF NOT EXISTS retry_cause int NULL;
    END IF;
END
$$;

-- The Retrying listing, in sequence order. Only a Scheduled row with a cause enters the index, so a
-- claim (which moves the row out of Scheduled) and every healthy job leave it untouched.
DO $$
BEGIN
    IF to_regclass('backwave.ix_backwave_jobs_retrying') IS NULL THEN
        CREATE INDEX IF NOT EXISTS ix_backwave_jobs_retrying
            ON backwave.jobs (sequence) WHERE state = 0 AND retry_cause IS NOT NULL;
    END IF;
END
$$;

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
-- The WHERE leaves a later version in place when this script runs on a schema stamped past it.
UPDATE backwave.schema_version SET version = 2 WHERE version < 2;
