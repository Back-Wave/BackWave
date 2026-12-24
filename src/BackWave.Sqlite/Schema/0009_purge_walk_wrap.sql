-- SQLite has no ADD COLUMN IF NOT EXISTS, so the migrator drops this ADD when the column is already there.
ALTER TABLE backwave_purge_walks ADD COLUMN wrapped_cutoff INTEGER NULL;

UPDATE backwave_schema_version SET version = 9 WHERE version < 9;
