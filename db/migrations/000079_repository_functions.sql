-- +goose Up
-- Logic the repositories used to repeat in SQL strings or run as several round trips (issue #171).
-- Additive only: nothing here changes existing tables, so it is safe to apply before the code that uses it.

-- A transaction's flow when only its sign is known: negative is a refund, anything else spend.
CREATE FUNCTION transaction_flow_by_sign(p_amount NUMERIC) RETURNS TEXT
LANGUAGE SQL IMMUTABLE AS $$
    SELECT CASE WHEN p_amount < 0 THEN 'refund' ELSE 'spend' END
$$;

-- The flow after an amount change: spend/refund follow the new sign, every other flow is kept (issue #119).
CREATE FUNCTION transaction_flow_on_amount(p_flow TEXT, p_old NUMERIC, p_new NUMERIC) RETURNS TEXT
LANGUAGE SQL IMMUTABLE AS $$
    SELECT CASE
        WHEN p_new IS DISTINCT FROM p_old AND p_flow IN ('spend', 'refund') THEN transaction_flow_by_sign(p_new)
        ELSE p_flow
    END
$$;

-- Each profile's open period: the one with the latest start date.
CREATE VIEW current_budget_period AS
SELECT p.budget_profile_id, p.id AS budget_period_id
FROM budget_period p
WHERE p.start_date = (SELECT max(x.start_date) FROM budget_period x WHERE x.budget_profile_id = p.budget_profile_id);

-- A Plaid link with its owner's display name, plan and last activity.
CREATE VIEW plaid_item_with_owner AS
SELECT pi.id, pi.user_id, pi.budget_profile_id, pi.access_token, pi.item_id, pi.institution_id, pi.institution_name,
       pi.status, pi.cursor, pi.last_synced_at, pi.created_at, pi.last_manual_resync_at, pi.disconnect_reason,
       pi.disconnected_at, pi.inactivity_notice_stage, pi.inactivity_notice_at,
       CASE WHEN length(trim(coalesce(u.first_name, '') || ' ' || coalesce(u.last_name, ''))) > 0
            THEN trim(coalesce(u.first_name, '') || ' ' || coalesce(u.last_name, ''))
            ELSE u.email END AS owner_name,
       u.plan AS owner_plan,
       u.last_active_at AS owner_last_active_at
FROM plaid_item pi
JOIN users u ON u.id = pi.user_id;

-- Soft-deletes a category, moving what used it to the replacement. One round trip, all or nothing.
CREATE PROCEDURE delete_category_and_reassign(p_id INT, p_user UUID, p_replacement INT)
LANGUAGE SQL AS $$
    UPDATE transaction SET category_id = p_replacement WHERE category_id = p_id;
    UPDATE fixed_expense SET category_id = p_replacement WHERE category_id = p_id;
    UPDATE category SET is_active = false WHERE id = p_id AND user_id = p_user AND NOT is_system;
$$;

-- Hides a payment method in one budget, moving its transactions, savings and bills to the replacement.
CREATE PROCEDURE delete_payment_method_and_reassign(p_id UUID, p_replacement UUID, p_profile UUID)
LANGUAGE SQL AS $$
    UPDATE transaction SET payment_method_id = p_replacement
    WHERE payment_method_id = p_id
      AND budget_period_id IN (SELECT bp.id FROM budget_period bp WHERE bp.budget_profile_id = p_profile);
    UPDATE savings_source SET payment_method_id = p_replacement WHERE payment_method_id = p_id AND budget_profile_id = p_profile;
    UPDATE fixed_expense SET payment_method_id = p_replacement WHERE payment_method_id = p_id AND budget_profile_id = p_profile;
    UPDATE payment_methods SET is_active = false
    WHERE id = p_id AND budget_person_id IN (SELECT m.id FROM budget_to_profile_mapping m WHERE m.budget_profile_id = p_profile);
$$;

-- Hides a payment method, clearing it from the bills and savings that named it.
CREATE PROCEDURE deactivate_payment_method(p_id UUID)
LANGUAGE SQL AS $$
    UPDATE fixed_expense SET payment_method_id = NULL WHERE payment_method_id = p_id;
    UPDATE savings_source SET payment_method_id = NULL WHERE payment_method_id = p_id;
    UPDATE payment_methods SET is_active = false WHERE id = p_id;
$$;

-- Soft-removes a budget member and hides their payment methods.
CREATE PROCEDURE soft_remove_person(p_person INT, p_profile UUID)
LANGUAGE SQL AS $$
    UPDATE payment_methods SET is_active = false WHERE budget_person_id = p_person;
    UPDATE budget_to_profile_mapping SET is_active = false WHERE id = p_person AND budget_profile_id = p_profile;
$$;

-- As soft_remove_person, first moving the member's transactions and income to a replacement.
CREATE PROCEDURE soft_remove_person_and_reassign(p_person INT, p_profile UUID, p_replacement_method UUID, p_replacement_person INT)
LANGUAGE SQL AS $$
    UPDATE transaction SET payment_method_id = p_replacement_method
    WHERE payment_method_id IN (SELECT pm.id FROM payment_methods pm WHERE pm.budget_person_id = p_person)
      AND budget_period_id IN (SELECT bp.id FROM budget_period bp WHERE bp.budget_profile_id = p_profile);
    UPDATE payment_methods SET is_active = false WHERE budget_person_id = p_person;
    UPDATE income_entry SET budget_person_id = p_replacement_person
    WHERE budget_person_id = p_person
      AND budget_period_id IN (SELECT bp.id FROM budget_period bp WHERE bp.budget_profile_id = p_profile);
    UPDATE budget_to_profile_mapping SET is_active = false WHERE id = p_person AND budget_profile_id = p_profile;
$$;

-- Creates a batch of suggestions with their transactions, all or nothing; returns the new ids in input order.
-- Suggestion i takes the transactions whose p_item_suggestion is i (1-based).
CREATE FUNCTION create_transfer_suggestions(
    p_profile UUID, p_kinds TEXT[], p_directions TEXT[], p_descriptions TEXT[], p_item_suggestion INT[], p_item_transaction UUID[])
RETURNS SETOF UUID
LANGUAGE plpgsql AS $$
DECLARE
    v_id UUID;
    i INT;
BEGIN
    FOR i IN 1 .. coalesce(cardinality(p_kinds), 0) LOOP
        INSERT INTO transfer_suggestion (budget_profile_id, kind, direction, description)
        VALUES (p_profile, p_kinds[i], p_directions[i], coalesce(p_descriptions[i], ''))
        RETURNING id INTO v_id;

        INSERT INTO transfer_suggestion_transaction (suggestion_id, transaction_id)
        SELECT v_id, t.tx FROM unnest(p_item_suggestion, p_item_transaction) AS t(sug, tx) WHERE t.sug = i;

        RETURN NEXT v_id;
    END LOOP;
END
$$;

-- +goose Down
DROP FUNCTION create_transfer_suggestions(UUID, TEXT[], TEXT[], TEXT[], INT[], UUID[]);
DROP PROCEDURE soft_remove_person_and_reassign(INT, UUID, UUID, INT);
DROP PROCEDURE soft_remove_person(INT, UUID);
DROP PROCEDURE deactivate_payment_method(UUID);
DROP PROCEDURE delete_payment_method_and_reassign(UUID, UUID, UUID);
DROP PROCEDURE delete_category_and_reassign(INT, UUID, INT);
DROP VIEW plaid_item_with_owner;
DROP VIEW current_budget_period;
DROP FUNCTION transaction_flow_on_amount(TEXT, NUMERIC, NUMERIC);
DROP FUNCTION transaction_flow_by_sign(NUMERIC);
