-- BackWave schema v7 (Postgres dialect). Idempotent: safe to run on every deploy.
-- v6 -> v7: the tables of BackWave Agents. Only new tables, so an N-1 node that neither reads nor writes
-- them keeps working.

-- state_blobs: insert-only agent state, keyed by the address the caller computes from the content. A row
-- lives as long as its workflow row, which the retention sweep deletes with the workflow's last member.
CREATE TABLE IF NOT EXISTS backwave.state_blobs (
    workflow_id uuid NOT NULL REFERENCES backwave.workflows (workflow_id) ON DELETE CASCADE,
    address     bytea NOT NULL CHECK (octet_length(address) = 32),
    content     bytea NOT NULL,
    PRIMARY KEY (workflow_id, address)
);

-- v1 seeds the row with an INSERT guarded by WHERE NOT EXISTS, so every later version stamps by UPDATE.
UPDATE backwave.schema_version SET version = 7;
