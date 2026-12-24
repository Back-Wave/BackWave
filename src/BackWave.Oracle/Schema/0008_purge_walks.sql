-- BackWave schema v8 (Oracle dialect). Idempotent: safe to run on every deploy.
-- v7 -> v8: the retention purge keeps its moving window's walk in the store, one row per terminal state class, so a
-- restart goes on from where the last call left it and every node moves the same walk. A purge call writes the row
-- the first time it needs it.
--
-- state_class: the TerminalStateClass value. terminal_at and sequence: the last job the walk passed. latest_cutoff:
-- the cutoff of the last call that led the walk. stalls: the calls in a row that could not move it.
--
-- A new table, so an N-1 node that never reads or writes it keeps working.
--
-- One anonymous PL/SQL block, shaped like v4's:
--   * It returns at once when the schema is already at v8 or later, so an N-1 node that boots after the
--     upgrade never stamps the version back down.
--   * ddl() swallows ORA-00955, so a node that lost the race to create the table no-ops, and retries
--     ORA-00054 and ORA-14411 (another session runs DDL on the same object).

DECLARE
    deployed NUMBER;

    -- Runs one DDL statement and ignores the "already exists" family, so a re-run converges.
    PROCEDURE ddl(statement IN VARCHAR2) IS
    BEGIN
        FOR attempt IN 1 .. 600 LOOP
            BEGIN
                EXECUTE IMMEDIATE statement;
                RETURN;
            EXCEPTION
                WHEN OTHERS THEN
                    -- -955 name already used by an existing object.
                    IF SQLCODE = -955 THEN
                        RETURN;
                    -- -54 resource busy, -14411 concurrent DDL on the same object: wait, then try again.
                    ELSIF SQLCODE IN (-54, -14411) AND attempt < 600 THEN
                        DBMS_SESSION.SLEEP(0.1);
                    ELSE
                        RAISE;
                    END IF;
            END;
        END LOOP;
    END;
BEGIN
    SELECT MAX(version) INTO deployed FROM backwave.schema_version;
    IF deployed >= 8 THEN
        RETURN;
    END IF;

    ddl(q'{CREATE TABLE backwave.purge_walks (
        state_class   NUMBER(10) NOT NULL PRIMARY KEY,
        terminal_at   TIMESTAMP(7) WITH TIME ZONE NOT NULL,
        sequence      NUMBER(19) NOT NULL,
        latest_cutoff TIMESTAMP(7) WITH TIME ZONE NOT NULL,
        stalls        NUMBER(10) NOT NULL
    )}');

    -- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by
    -- UPDATE. The guard keeps a later version's stamp in place.
    EXECUTE IMMEDIATE q'{UPDATE backwave.schema_version SET version = 8 WHERE version < 8}';
END;
