ALTER TABLE backwave.purge_walks ADD COLUMN IF NOT EXISTS wrapped_cutoff timestamptz NULL;

UPDATE backwave.schema_version SET version = 11;
