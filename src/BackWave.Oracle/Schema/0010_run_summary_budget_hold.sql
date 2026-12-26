-- The budget that holds a run, as the run summary refresher read it. The texts are sized like the row's other
-- governance text. Nullable with no default, so each ADD is a dictionary-only change that rewrites no rows. Each
-- column has its own ADD, so a run that stopped part way adds the columns it did not add.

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
    IF deployed >= 10 THEN
        RETURN;
    END IF;

    ddl(q'{ALTER TABLE backwave.agent_runs ADD (budget_hold_effect VARCHAR2(1000 CHAR) NULL)}');
    ddl(q'{ALTER TABLE backwave.agent_runs ADD (budget_hold_scope_key VARCHAR2(1000 CHAR) NULL)}');
    ddl(q'{ALTER TABLE backwave.agent_runs ADD (budget_hold_scope_value VARCHAR2(1000 CHAR) NULL)}');
    ddl(q'{ALTER TABLE backwave.agent_runs ADD (budget_hold_unit VARCHAR2(1000 CHAR) NULL)}');
    ddl(q'{ALTER TABLE backwave.agent_runs ADD (budget_hold_bound NUMBER(19) NULL)}');
    ddl(q'{ALTER TABLE backwave.agent_runs ADD (budget_hold_since NUMBER(19) NULL)}');

    EXECUTE IMMEDIATE q'{UPDATE backwave.schema_version SET version = 10 WHERE version < 10}';
END;
