-- +goose Up

-- Which bank link (plaid_item) delivered a Plaid-imported transaction. NULL = source unknown (rows imported
-- before this column), never "manual". SET NULL: deleting a link row keeps the history it imported.
-- See docs/features/transaction-plaid-item-link.md.
ALTER TABLE transaction
    ADD COLUMN plaid_item_id UUID NULL REFERENCES plaid_item(id) ON DELETE SET NULL;

CREATE INDEX idx_transaction_plaid_item_id ON transaction (plaid_item_id)
    WHERE plaid_item_id IS NOT NULL;

-- +goose Down
DROP INDEX IF EXISTS idx_transaction_plaid_item_id;
ALTER TABLE transaction
    DROP COLUMN IF EXISTS plaid_item_id;
