-- BackWave schema v6 (Oracle dialect). Idempotent: safe to run on every deploy.
-- v5 -> v6: record that an operator cancelled a workflow, so the store rejects a later append to it.
--
-- cancelled_at: when an operator cancelled the workflow, NULL if nobody has. Set once and never cleared.
-- An append reads it under the workflow row lock (SELECT ... FOR UPDATE), and the cancel writes it under
-- the same lock.
--
-- Nullable with no default, so the ADD is a dictionary-only change that rewrites no rows, and an N-1 node
-- that neither reads nor writes the column keeps working. An N-1 node does not check the mark, so an
-- append it makes is not rejected until the whole fleet runs v6.
--
-- One anonymous PL/SQL block, shaped like v2's:
--   * It returns at once when the schema is already at v6 or later, so an N-1 node that boots after the
--     upgrade never stamps the version back down.
--   * ddl() swallows ORA-01430, so a node that lost the race to add the column no-ops, and retries
--     ORA-00054 and ORA-14411 (another session runs DDL on the same table).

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
                    -- -1430 column exists.
                    IF SQLCODE = -1430 THEN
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
    IF deployed >= 6 THEN
        RETURN;
    END IF;

    ddl(q'{ALTER TABLE backwave.workflows ADD (cancelled_at TIMESTAMP(7) WITH TIME ZONE NULL)}');

    -- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by
    -- UPDATE. The guard keeps a later version's stamp in place.
    EXECUTE IMMEDIATE q'{UPDATE backwave.schema_version SET version = 6 WHERE version < 6}';
END;
