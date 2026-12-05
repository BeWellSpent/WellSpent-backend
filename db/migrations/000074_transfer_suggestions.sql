-- +goose Up

-- Transfers the app cannot place on its own, offered to the user to decide (docs/features/transfer-suggestions.md).
-- A suggestion is a matching pair (two rows) or a group of unpaired transfers with one description.
CREATE TABLE transfer_suggestion (
  id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
  budget_profile_id UUID NOT NULL REFERENCES budget_profile(id) ON DELETE CASCADE,
  kind TEXT NOT NULL CHECK (kind IN ('pair', 'group')),
  direction TEXT NULL CHECK (direction IN ('in', 'out')),
  description TEXT NOT NULL DEFAULT '',
  status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'resolved')),
  resolution TEXT NULL CHECK (resolution IN ('my_accounts', 'income', 'refund', 'dismiss')),
  created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  resolved_at TIMESTAMPTZ NULL,
  resolved_by UUID NULL REFERENCES users(id) ON DELETE SET NULL
);
CREATE INDEX idx_transfer_suggestion_profile_status ON transfer_suggestion (budget_profile_id, status);

CREATE TABLE transfer_suggestion_transaction (
  suggestion_id UUID NOT NULL REFERENCES transfer_suggestion(id) ON DELETE CASCADE,
  transaction_id UUID NOT NULL REFERENCES transaction(id) ON DELETE CASCADE,
  PRIMARY KEY (suggestion_id, transaction_id)
);
-- A row is suggested once, ever: a dismissed one is never asked about again.
CREATE UNIQUE INDEX uq_transfer_suggestion_transaction ON transfer_suggestion_transaction (transaction_id);

-- +goose Down
DROP TABLE transfer_suggestion_transaction;
DROP TABLE transfer_suggestion;
