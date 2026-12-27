-- BackWave schema v7 (SQL Server dialect). Idempotent: safe to run on every deploy.
-- v6 -> v7: record that an operator cancelled a workflow, so the store rejects a later append to it.

-- cancelled_at: when an operator cancelled the workflow, NULL if nobody has. Set once and never cleared.
-- An append reads it under a shared lock on the workflow row held to commit, and the cancel writes it
-- under the row's exclusive lock.
--
-- Nullable with no default, so the ADD is a metadata-only change that rewrites no rows, and an N-1 node
-- that neither reads nor writes the column keeps working. An N-1 node does not check the mark, so an
-- append it makes is not rejected until the whole fleet runs v7.
IF COL_LENGTH('backwave.workflows', 'cancelled_at') IS NULL
    ALTER TABLE backwave.workflows ADD cancelled_at datetimeoffset(7) NULL;

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
-- The WHERE leaves a later version in place when this script runs on a schema stamped past it.
UPDATE backwave.schema_version SET version = 7 WHERE version < 7;
