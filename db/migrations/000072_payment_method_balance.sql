-- +goose Up

-- What is owed on a credit card, and where that figure came from. A bank-linked card takes the bank's
-- reported balance (source 'plaid', refreshed on link, refresh and sync); a manual card takes an opening
-- balance the user enters once (source 'manual'). NULL until known. See docs/features/card-balances.md.
ALTER TABLE payment_methods ADD COLUMN balance_owed NUMERIC(15,4) NULL;
ALTER TABLE payment_methods ADD COLUMN balance_as_of TIMESTAMPTZ NULL;
ALTER TABLE payment_methods ADD COLUMN balance_source TEXT NULL CHECK (balance_source IN ('plaid', 'manual'));

-- +goose Down
ALTER TABLE payment_methods DROP COLUMN balance_source;
ALTER TABLE payment_methods DROP COLUMN balance_as_of;
ALTER TABLE payment_methods DROP COLUMN balance_owed;
