-- Nullable with no default, so the ADD is a metadata-only change that rewrites no rows.
IF COL_LENGTH('backwave.purge_walks', 'wrapped_cutoff') IS NULL
    ALTER TABLE backwave.purge_walks ADD wrapped_cutoff datetimeoffset(7) NULL;

UPDATE backwave.schema_version SET version = 10 WHERE version < 10;
