-- +goose Up

-- When a login session first began. Rotation issues a new row every refresh, so created_at restarts each time;
-- this is carried forward unchanged so a session can be capped at an absolute age. Existing rows start from their own created_at.
ALTER TABLE refresh_token
    ADD COLUMN session_started_at TIMESTAMPTZ NOT NULL DEFAULT NOW();

UPDATE refresh_token SET session_started_at = created_at;

-- +goose Down
ALTER TABLE refresh_token
    DROP COLUMN IF EXISTS session_started_at;
