-- +goose Up

-- How a budget's periods are cut: 'calendar' (1st to last day of the month) or
-- 'paydays' (open until a qualifying starting paycheck or the close-by day).
ALTER TABLE budget_profile
  ADD COLUMN period_mode TEXT NOT NULL DEFAULT 'calendar' CHECK (period_mode IN ('calendar', 'paydays')),
  ADD COLUMN period_close_day INTEGER NULL CHECK (period_close_day BETWEEN 1 AND 31);

-- The pay day that starts a new period. At most one per person is enforced by the app.
ALTER TABLE income_source
  ADD COLUMN starts_period BOOLEAN NOT NULL DEFAULT FALSE;

-- False while end_date is only the expected end of an open paydays period.
ALTER TABLE budget_period
  ADD COLUMN end_confirmed BOOLEAN NOT NULL DEFAULT TRUE;

-- Budgets that already follow a pay schedule keep doing so.
UPDATE budget_profile bp
SET period_mode = 'paydays'
WHERE EXISTS (
  SELECT 1 FROM income_source s
  WHERE s.budget_profile_id = bp.id
    AND s.anchor_date IS NOT NULL
    AND s.payment_frequency <> 'one_off'
    AND s.effective_to IS NULL
);

-- Close-by day for monthly paydays budgets: the day after the latest current payday of the month
-- (31 = last day wraps to the 1st), so the default never cuts before the real payday.
UPDATE budget_profile bp
SET period_close_day = COALESCE((
  SELECT CASE WHEN MAX(EXTRACT(DAY FROM s.anchor_date)) >= 31 THEN 1 ELSE MAX(EXTRACT(DAY FROM s.anchor_date))::int + 1 END
  FROM income_source s
  WHERE s.budget_profile_id = bp.id AND s.anchor_date IS NOT NULL
    AND s.payment_frequency = 'monthly' AND s.effective_to IS NULL
), 1)
WHERE bp.period_mode = 'paydays' AND bp.cycle = 'monthly';

-- The open period of a paydays budget is provisional.
UPDATE budget_period p
SET end_confirmed = FALSE
FROM budget_profile bp
WHERE bp.id = p.budget_profile_id
  AND bp.period_mode = 'paydays'
  AND p.start_date = (SELECT MAX(start_date) FROM budget_period WHERE budget_profile_id = bp.id);

-- +goose Down
ALTER TABLE budget_period DROP COLUMN IF EXISTS end_confirmed;
ALTER TABLE income_source DROP COLUMN IF EXISTS starts_period;
ALTER TABLE budget_profile DROP COLUMN IF EXISTS period_close_day, DROP COLUMN IF EXISTS period_mode;
