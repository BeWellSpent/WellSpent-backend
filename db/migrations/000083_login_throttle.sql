-- +goose Up

-- Per-account login throttle (issue #161): attempts counted in the current window, kept in the database so it
-- holds across Cloud Run instances. Not on the wire.
ALTER TABLE users
    ADD COLUMN login_attempt_count INTEGER NOT NULL DEFAULT 0,
    ADD COLUMN login_window_started_at TIMESTAMPTZ NULL;

-- +goose Down
ALTER TABLE users
    DROP COLUMN IF EXISTS login_window_started_at,
    DROP COLUMN IF EXISTS login_attempt_count;
