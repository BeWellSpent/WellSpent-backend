-- +goose Up

-- Carryover and the new-period review are removed (issue #134); nothing reads or writes these any more.
-- Prod had no carried rows and carryover off everywhere when this was written.
DROP INDEX IF EXISTS idx_transaction_carried_from;
ALTER TABLE transaction DROP COLUMN IF EXISTS carried_from_budget_period_id;
ALTER TABLE budget_profile DROP COLUMN IF EXISTS carryover_enabled;
ALTER TABLE budget_period DROP COLUMN IF EXISTS needs_review;

-- +goose Down
-- Forward-only: re-add the columns by hand if ever needed (defaults FALSE / NULL).
ALTER TABLE budget_period ADD COLUMN IF NOT EXISTS needs_review BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE budget_profile ADD COLUMN IF NOT EXISTS carryover_enabled BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE transaction ADD COLUMN IF NOT EXISTS carried_from_budget_period_id UUID NULL REFERENCES budget_period(id) ON DELETE SET NULL;
