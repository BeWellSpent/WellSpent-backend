-- +goose Up

-- A pending forgot-password code: only a hash is kept, with its expiry, the wrong guesses made so far and when
-- it was sent (the resend cooldown). Not on the wire. All four are cleared once the code is redeemed.
ALTER TABLE users
    ADD COLUMN password_reset_code_hash TEXT NULL,
    ADD COLUMN password_reset_expires_at TIMESTAMPTZ NULL,
    ADD COLUMN password_reset_attempts INTEGER NOT NULL DEFAULT 0,
    ADD COLUMN password_reset_last_sent_at TIMESTAMPTZ NULL;

-- +goose Down
ALTER TABLE users
    DROP COLUMN IF EXISTS password_reset_last_sent_at,
    DROP COLUMN IF EXISTS password_reset_attempts,
    DROP COLUMN IF EXISTS password_reset_expires_at,
    DROP COLUMN IF EXISTS password_reset_code_hash;
