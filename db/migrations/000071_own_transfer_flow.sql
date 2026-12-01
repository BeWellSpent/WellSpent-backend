-- +goose Up

-- A new flow: money moved between the person's own accounts. Neutral in both directions (not spending,
-- not income); see docs/features/own-account-transfers.md. Fixed-expense templates keep their narrower set.
ALTER TABLE transaction DROP CONSTRAINT IF EXISTS transaction_flow_check;
ALTER TABLE transaction
  ADD CONSTRAINT transaction_flow_check
  CHECK (flow IN ('spend', 'refund', 'income', 'transfer', 'payment', 'own_transfer'));

-- +goose Down
UPDATE transaction SET flow = 'transfer' WHERE flow = 'own_transfer';
ALTER TABLE transaction DROP CONSTRAINT IF EXISTS transaction_flow_check;
ALTER TABLE transaction
  ADD CONSTRAINT transaction_flow_check
  CHECK (flow IN ('spend', 'refund', 'income', 'transfer', 'payment'));
