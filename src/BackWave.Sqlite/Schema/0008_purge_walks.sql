-- BackWave SQLite schema v8. Idempotent: safe to run on every deploy.
-- v7 -> v8: the retention purge keeps its moving window's walk in the file, one row per terminal state class, so a
-- restart goes on from where the last call left it and every process moves the same walk. Only a new table, so an
-- N-1 process that neither reads nor writes it keeps working. A purge call writes the row the first time it needs it.

-- state_class: the TerminalStateClass value. terminal_at and sequence: the last job the walk passed. latest_cutoff:
-- the cutoff of the last call that led the walk. stalls: the calls in a row that could not move it. Instants are ticks.
CREATE TABLE IF NOT EXISTS backwave_purge_walks (
    state_class   INTEGER NOT NULL PRIMARY KEY,
    terminal_at   INTEGER NOT NULL,
    sequence      INTEGER NOT NULL,
    latest_cutoff INTEGER NOT NULL,
    stalls        INTEGER NOT NULL
);

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
UPDATE backwave_schema_version SET version = 8 WHERE version < 8;
