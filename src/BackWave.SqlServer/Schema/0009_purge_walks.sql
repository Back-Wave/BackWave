-- BackWave schema v9 (SQL Server dialect). Idempotent: safe to run on every deploy.
-- v8 -> v9: the retention purge keeps its moving window's walk in the store, one row per terminal state class, so a
-- restart goes on from where the last call left it and every node moves the same walk. A purge call writes the row
-- the first time it needs it.
--
-- state_class: the TerminalStateClass value. terminal_at and sequence: the last job the walk passed. latest_cutoff:
--   the cutoff of the last call that led the walk. stalls: the calls in a row that could not move it.
--
-- A new table, so an N-1 node that never reads or writes it keeps working.
IF OBJECT_ID('backwave.purge_walks', 'U') IS NULL
    CREATE TABLE backwave.purge_walks (
        state_class   int NOT NULL PRIMARY KEY,
        terminal_at   datetimeoffset(7) NOT NULL,
        [sequence]    bigint NOT NULL,
        latest_cutoff datetimeoffset(7) NOT NULL,
        stalls        int NOT NULL
    );

UPDATE backwave.schema_version SET version = 9 WHERE version < 9;
