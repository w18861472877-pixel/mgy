-- Additive migration: existing text-only conversations remain unchanged.
ALTER TABLE ai_message ADD COLUMN IF NOT EXISTS images jsonb NOT NULL DEFAULT '[]'::jsonb;
