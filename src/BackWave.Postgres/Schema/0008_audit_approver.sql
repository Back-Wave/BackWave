-- BackWave schema v8 (Postgres dialect). Idempotent: safe to run on every deploy.
-- v7 -> v8: a governance record names the approver whose answer a decision weighed, in plain text.

-- approver: who approved or rejected the action a decision record weighs, NULL for every other record.
--
-- Nullable with no default, so the ADD is a catalog-only change that rewrites no rows, and an N-1 node
-- that neither reads nor writes the column keeps working. Its records read back with no approver.
--
-- policy_version stays: an N-1 node still names it in its insert. No v8 node reads or writes it.
ALTER TABLE backwave.agent_audit ADD COLUMN IF NOT EXISTS approver text NULL;

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
UPDATE backwave.schema_version SET version = 8;
