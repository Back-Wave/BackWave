-- The budget that holds a run, as the run summary refresher read it. Nullable with no default, so each ADD is a
-- catalog-only change that rewrites no rows, and a node of an earlier version, which names its columns, keeps working.
ALTER TABLE backwave.agent_runs
    ADD COLUMN IF NOT EXISTS budget_hold_effect text NULL,
    ADD COLUMN IF NOT EXISTS budget_hold_scope_key text NULL,
    ADD COLUMN IF NOT EXISTS budget_hold_scope_value text NULL,
    ADD COLUMN IF NOT EXISTS budget_hold_unit text NULL,
    ADD COLUMN IF NOT EXISTS budget_hold_bound bigint NULL,
    ADD COLUMN IF NOT EXISTS budget_hold_since bigint NULL;

UPDATE backwave.schema_version SET version = 12;
