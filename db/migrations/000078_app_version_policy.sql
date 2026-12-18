-- +goose Up
-- The minimum client build per platform, set by the operator at release time (issue #169).
-- No row means nothing is enforced. Replaces raising Cloud Run env vars, which cost a revision
-- and left no record of who changed it or when.
CREATE TABLE app_version_policy (
    platform      TEXT PRIMARY KEY CHECK (platform IN ('ios', 'android')),
    minimum_build INTEGER NOT NULL CHECK (minimum_build >= 1),
    -- Same schemes the service accepts, so a typo can never block people with nowhere to go.
    update_url    TEXT NOT NULL CHECK (update_url ~ '^(https|itms-beta|itms-apps)://'),
    updated_at    TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- +goose Down
DROP TABLE IF EXISTS app_version_policy;
