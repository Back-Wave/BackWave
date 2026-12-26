-- The budget that holds a run, as the run summary refresher read it. SQLite has no ADD COLUMN IF NOT EXISTS, so the
-- migrator drops each ADD whose column is already there.
ALTER TABLE backwave_agent_runs ADD COLUMN budget_hold_effect TEXT NULL;
ALTER TABLE backwave_agent_runs ADD COLUMN budget_hold_scope_key TEXT NULL;
ALTER TABLE backwave_agent_runs ADD COLUMN budget_hold_scope_value TEXT NULL;
ALTER TABLE backwave_agent_runs ADD COLUMN budget_hold_unit TEXT NULL;
ALTER TABLE backwave_agent_runs ADD COLUMN budget_hold_bound INTEGER NULL;
ALTER TABLE backwave_agent_runs ADD COLUMN budget_hold_since INTEGER NULL;

UPDATE backwave_schema_version SET version = 10 WHERE version < 10;
