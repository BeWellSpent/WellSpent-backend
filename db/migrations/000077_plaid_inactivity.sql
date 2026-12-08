-- +goose Up

-- Why and when a bank link was disconnected, and how far its owner's inactivity notices have gone (0 none,
-- 1 at 30 days, 2 at 45, 3 at 55). See docs/features/plaid-inactivity-disconnect.md.
ALTER TABLE plaid_item
    ADD COLUMN disconnect_reason TEXT NULL
        CHECK (disconnect_reason IN ('inactivity', 'user', 'error_timeout', 'plan_ineligible', 'account_deleted')),
    ADD COLUMN disconnected_at TIMESTAMPTZ NULL,
    ADD COLUMN inactivity_notice_stage INTEGER NOT NULL DEFAULT 0 CHECK (inactivity_notice_stage BETWEEN 0 AND 3),
    ADD COLUMN inactivity_notice_at TIMESTAMPTZ NULL;

-- +goose Down
ALTER TABLE plaid_item
    DROP COLUMN IF EXISTS inactivity_notice_at,
    DROP COLUMN IF EXISTS inactivity_notice_stage,
    DROP COLUMN IF EXISTS disconnected_at,
    DROP COLUMN IF EXISTS disconnect_reason;
