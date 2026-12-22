-- +goose Up

-- A user's own colour for a shared system category. The category row stays the default; recolouring it used to rewrite it for everyone.
CREATE TABLE user_category_color (
    user_id     UUID    NOT NULL REFERENCES users (id) ON DELETE CASCADE,
    category_id INTEGER NOT NULL REFERENCES category (id) ON DELETE CASCADE,
    color       TEXT    NOT NULL,
    PRIMARY KEY (user_id, category_id)
);

-- +goose Down
DROP TABLE IF EXISTS user_category_color;
