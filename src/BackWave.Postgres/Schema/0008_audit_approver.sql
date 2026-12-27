-- BackWave schema v8 (Postgres dialect). Idempotent: safe to run on every deploy.
-- A column is added only when the catalog lacks it: ALTER TABLE locks the table before it tests IF NOT EXISTS,
-- so a run on a schema that already has the column would wait for live nodes.
-- v7 -> v8: a governance record names the approver whose answer a decision weighed, in plain text.

-- approver: who approved or rejected the action a decision record weighs, NULL for every other record.
--
-- Nullable with no default, so the ADD is a catalog-only change that rewrites no rows, and an N-1 node
-- that neither reads nor writes the column keeps working. Its records read back with no approver.
--
-- policy_version stays: an N-1 node still names it in its insert. No v8 node reads or writes it.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute
                   WHERE attrelid = 'backwave.agent_audit'::regclass AND attname = 'approver' AND NOT attisdropped) THEN
        ALTER TABLE backwave.agent_audit ADD COLUMN IF NOT EXISTS approver text NULL;
    END IF;
END
$$;

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
-- The WHERE leaves a later version in place when this script runs on a schema stamped past it.
UPDATE backwave.schema_version SET version = 8 WHERE version < 8;
