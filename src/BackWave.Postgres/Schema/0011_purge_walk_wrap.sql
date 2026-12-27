-- A column is added only when the catalog lacks it: ALTER TABLE locks the table before it tests IF NOT EXISTS,
-- so a run on a schema that already has the column would wait for live nodes.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute
                   WHERE attrelid = 'backwave.purge_walks'::regclass AND attname = 'wrapped_cutoff' AND NOT attisdropped) THEN
        ALTER TABLE backwave.purge_walks ADD COLUMN IF NOT EXISTS wrapped_cutoff timestamptz NULL;
    END IF;
END
$$;

UPDATE backwave.schema_version SET version = 11 WHERE version < 11;
