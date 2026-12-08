-- +goose Up

-- When each user last signed in (password, Google, Apple, sign-up) and last used the app (a session refresh,
-- written at most hourly). Not on the wire. See docs/features/user-activity.md.
ALTER TABLE users
    ADD COLUMN last_logged_in_at TIMESTAMPTZ NULL,
    ADD COLUMN last_active_at TIMESTAMPTZ NULL;

-- Rotating refresh tokens already record use (a new row each refresh), so existing users start from their newest.
UPDATE users u
   SET last_active_at = r.latest
  FROM (SELECT user_id, MAX(created_at) AS latest FROM refresh_token GROUP BY user_id) r
 WHERE r.user_id = u.id;

-- +goose Down
ALTER TABLE users
    DROP COLUMN IF EXISTS last_active_at,
    DROP COLUMN IF EXISTS last_logged_in_at;
