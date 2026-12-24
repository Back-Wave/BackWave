-- Nullable with no default, so the ADD is a dictionary-only change that rewrites no rows.

DECLARE
    deployed NUMBER;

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
                    -- -54 resource busy, -14411 concurrent DDL on the same object.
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
    IF deployed >= 9 THEN
        RETURN;
    END IF;

    ddl(q'{ALTER TABLE backwave.purge_walks ADD (wrapped_cutoff TIMESTAMP(7) WITH TIME ZONE NULL)}');

    EXECUTE IMMEDIATE q'{UPDATE backwave.schema_version SET version = 9 WHERE version < 9}';
END;
