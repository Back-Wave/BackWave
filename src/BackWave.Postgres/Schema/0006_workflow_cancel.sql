-- BackWave schema v6 (Postgres dialect). Idempotent: safe to run on every deploy.
-- A column is added only when the catalog lacks it: ALTER TABLE locks the table before it tests IF NOT EXISTS,
-- so a run on a schema that already has the column would wait for live nodes.
-- v5 -> v6: record that an operator cancelled a workflow, so the store rejects a later append to it.

-- cancelled_at: when an operator cancelled the workflow, NULL if nobody has. Set once and never cleared.
-- An append reads it under a share lock on the workflow row, and the cancel writes it under the row lock.
--
-- Nullable with no default, so the ADD is a catalog-only change that rewrites no rows, and an N-1 node
-- that neither reads nor writes the column keeps working. An N-1 node does not check the mark, so an
-- append it makes is not rejected until the whole fleet runs v6.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute
                   WHERE attrelid = 'backwave.workflows'::regclass AND attname = 'cancelled_at' AND NOT attisdropped) THEN
        ALTER TABLE backwave.workflows ADD COLUMN IF NOT EXISTS cancelled_at timestamptz NULL;
    END IF;
END
$$;

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
-- The WHERE leaves a later version in place when this script runs on a schema stamped past it.
UPDATE backwave.schema_version SET version = 6 WHERE version < 6;
