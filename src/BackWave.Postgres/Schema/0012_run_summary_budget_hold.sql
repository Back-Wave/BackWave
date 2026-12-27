-- A column is added only when the catalog lacks it: ALTER TABLE locks the table before it tests IF NOT EXISTS,
-- so a run on a schema that already has the column would wait for live nodes.
-- Nullable with no default, so each ADD is a catalog-only change that rewrites no rows.
DO $$
BEGIN
    IF (SELECT count(*) FROM pg_catalog.pg_attribute
        WHERE attrelid = 'backwave.agent_runs'::regclass AND attname IN (
            'budget_hold_effect', 'budget_hold_scope_key', 'budget_hold_scope_value', 'budget_hold_unit',
            'budget_hold_bound', 'budget_hold_since') AND NOT attisdropped) < 6 THEN
        ALTER TABLE backwave.agent_runs
            ADD COLUMN IF NOT EXISTS budget_hold_effect text NULL,
            ADD COLUMN IF NOT EXISTS budget_hold_scope_key text NULL,
            ADD COLUMN IF NOT EXISTS budget_hold_scope_value text NULL,
            ADD COLUMN IF NOT EXISTS budget_hold_unit text NULL,
            ADD COLUMN IF NOT EXISTS budget_hold_bound bigint NULL,
            ADD COLUMN IF NOT EXISTS budget_hold_since bigint NULL;
    END IF;
END
$$;

UPDATE backwave.schema_version SET version = 12 WHERE version < 12;
