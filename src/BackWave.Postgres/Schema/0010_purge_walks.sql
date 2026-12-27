-- BackWave schema v10 (Postgres dialect). Idempotent: safe to run on every deploy.
-- v9 -> v10: the retention purge keeps its moving window's walk in the store, one row per terminal state class, so a
-- restart goes on from where the last call left it and every node moves the same walk. Only a new table, so an N-1
-- node that neither reads nor writes it keeps working. A purge call writes the row the first time it needs it.

-- state_class: the TerminalStateClass value. terminal_at and sequence: the last job the walk passed. latest_cutoff:
-- the cutoff of the last call that led the walk. stalls: the calls in a row that could not move it.
CREATE TABLE IF NOT EXISTS backwave.purge_walks (
    state_class   int PRIMARY KEY,
    terminal_at   timestamptz NOT NULL,
    sequence      bigint NOT NULL,
    latest_cutoff timestamptz NOT NULL,
    stalls        int NOT NULL
);

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
-- The WHERE leaves a later version in place when this script runs on a schema stamped past it.
UPDATE backwave.schema_version SET version = 10 WHERE version < 10;
