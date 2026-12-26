-- The budget that holds a run, as the run summary refresher read it. No query compares these texts, so they are
-- nvarchar(max) like the other free text of the row. Nullable with no default, so each ADD is a metadata-only change
-- that rewrites no rows.
IF COL_LENGTH('backwave.agent_runs', 'budget_hold_effect') IS NULL
    ALTER TABLE backwave.agent_runs ADD budget_hold_effect nvarchar(max) NULL;
IF COL_LENGTH('backwave.agent_runs', 'budget_hold_scope_key') IS NULL
    ALTER TABLE backwave.agent_runs ADD budget_hold_scope_key nvarchar(max) NULL;
IF COL_LENGTH('backwave.agent_runs', 'budget_hold_scope_value') IS NULL
    ALTER TABLE backwave.agent_runs ADD budget_hold_scope_value nvarchar(max) NULL;
IF COL_LENGTH('backwave.agent_runs', 'budget_hold_unit') IS NULL
    ALTER TABLE backwave.agent_runs ADD budget_hold_unit nvarchar(max) NULL;
IF COL_LENGTH('backwave.agent_runs', 'budget_hold_bound') IS NULL
    ALTER TABLE backwave.agent_runs ADD budget_hold_bound bigint NULL;
IF COL_LENGTH('backwave.agent_runs', 'budget_hold_since') IS NULL
    ALTER TABLE backwave.agent_runs ADD budget_hold_since bigint NULL;

UPDATE backwave.schema_version SET version = 11 WHERE version < 11;
