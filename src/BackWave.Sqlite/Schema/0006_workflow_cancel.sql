-- BackWave SQLite schema v6.
-- v5 -> v6: record that an operator cancelled a workflow, so the store rejects a later append to it.

-- cancelled_at: when an operator cancelled the workflow, in UTC ticks, NULL if nobody has. Set once and
-- never cleared. SQLite runs one writer at a time. An append in a deferred caller transaction can read it
-- before a cancel writes it, but its first write then fails with SQLITE_BUSY_SNAPSHOT and commits nothing.
--
-- SQLite has no ADD COLUMN IF NOT EXISTS, so the migrator drops this ADD when the column is already
-- there. Nullable, so an N-1 node that neither reads nor writes the column keeps working. An N-1 node
-- does not check the mark, so an append it makes is not rejected until every node runs v6.
ALTER TABLE backwave_workflows ADD COLUMN cancelled_at INTEGER NULL;

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
-- The WHERE leaves a later version in place when this script runs on a schema stamped past it.
UPDATE backwave_schema_version SET version = 6 WHERE version < 6;
