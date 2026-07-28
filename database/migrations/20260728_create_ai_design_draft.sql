CREATE TABLE IF NOT EXISTS ai_design_draft (
    owner_user_id integer NOT NULL REFERENCES app_user(id) ON DELETE CASCADE,
    source_hash char(64) NOT NULL,
    data_scope text NOT NULL DEFAULT '',
    question text NOT NULL DEFAULT '',
    content text NOT NULL DEFAULT '',
    completed_batches integer NOT NULL DEFAULT 0,
    total_batches integer NOT NULL DEFAULT 0,
    source_units integer NOT NULL DEFAULT 0,
    page_count integer NOT NULL DEFAULT 0,
    status text NOT NULL DEFAULT 'draft',
    model text NOT NULL DEFAULT '',
    skill_version text NOT NULL DEFAULT '',
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (owner_user_id, source_hash)
);

CREATE INDEX IF NOT EXISTS idx_ai_design_draft_updated
    ON ai_design_draft(owner_user_id, updated_at DESC);
