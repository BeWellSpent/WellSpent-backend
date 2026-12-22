namespace WellSpent.Infrastructure.Persistence;

/// <summary>Column lists aliased to entity property names; Dapper.AOT matches by name and our columns are snake_case.</summary>
internal static class SqlColumns
{
    public const string AppAttestKey = "key_id as KeyId, public_key as PublicKey, sign_count as SignCount, environment as Environment, created_at as CreatedAt, last_used_at as LastUsedAt";

    public const string BudgetPeriodPlan = "id as Id, budget_period_id as BudgetPeriodId, category_id as CategoryId, budget_person_id as BudgetPersonId, planned_amount as PlannedAmount";

    public const string ExpenseAllocation = "id as Id, budget_profile_id as BudgetProfileId, category_id as CategoryId, budget_person_id as BudgetPersonId, planned_amount as PlannedAmount";

    public const string BudgetInvite = "id as Id, budget_profile_id as BudgetProfileId, email as Email, role as Role, token as Token, status as Status, invited_by as InvitedBy, budget_person_id as BudgetPersonId, expires_at as ExpiresAt, created_at as CreatedAt";

    public const string RefreshToken = "id as Id, user_id as UserId, device_id as DeviceId, token_hash as TokenHash, lifetime_seconds as LifetimeSeconds, created_at as CreatedAt, session_started_at as SessionStartedAt, expires_at as ExpiresAt, revoked_at as RevokedAt, last_used_at as LastUsedAt";

    public const string Notification = "id as Id, user_id as UserId, budget_profile_id as BudgetProfileId, alert_type as AlertType, title as Title, body as Body, is_read as IsRead, created_at as CreatedAt";

    public const string AlertSubscription = "id as Id, user_id as UserId, budget_profile_id as BudgetProfileId, alert_type as AlertType, channel as Channel, threshold_pct as ThresholdPct, threshold_scope as ThresholdScope, category_id as CategoryId, notify_all_members as NotifyAllMembers, created_at as CreatedAt";

    public const string DeviceToken = "id as Id, user_id as UserId, platform as Platform, token as Token, created_at as CreatedAt, updated_at as UpdatedAt";

    public const string User = "id as Id, email as Email, hashed_password as HashedPassword, first_name as FirstName, last_name as LastName, is_active as IsActive, is_superuser as IsSuperuser, is_verified as IsVerified, created_at as CreatedAt, last_logged_in_at as LastLoggedInAt, last_active_at as LastActiveAt, country_code as CountryCode, state_code as StateCode, filing_status as FilingStatus, tax_payment_frequency as TaxPaymentFrequency, language as Language, currency as Currency, email_verification_token as EmailVerificationToken, email_verification_expires_at as EmailVerificationExpiresAt, email_verification_last_sent_at as EmailVerificationLastSentAt, status as Status, active_until as ActiveUntil, plan as Plan, account_type as AccountType, attested as Attested";

    public const string OAuthAccount = "id as Id, user_id as UserId, oauth_name as OauthName, account_id as AccountId, account_email as AccountEmail, refresh_token as RefreshToken";

    public const string PlaidItem = "id as Id, user_id as UserId, budget_profile_id as BudgetProfileId, access_token as AccessToken, item_id as ItemId, institution_id as InstitutionId, institution_name as InstitutionName, status as Status, cursor as Cursor, last_synced_at as LastSyncedAt, created_at as CreatedAt, last_manual_resync_at as LastManualResyncAt, disconnect_reason as DisconnectReason, disconnected_at as DisconnectedAt, inactivity_notice_stage as InactivityNoticeStage, inactivity_notice_at as InactivityNoticeAt";

    public const string TransactionReview = "id as Id, budget_period_id as BudgetPeriodId, transaction_id as TransactionId, matched_transaction_id as MatchedTransactionId, match_score as MatchScore, status as Status, created_at as CreatedAt";

    public const string TransferSuggestion = "id as Id, budget_profile_id as BudgetProfileId, kind as Kind, direction as Direction, description as Description, status as Status, resolution as Resolution, created_at as CreatedAt, resolved_at as ResolvedAt, resolved_by as ResolvedBy";

    public const string Transaction = "id as Id, name as Name, amount as Amount, planned_amount as PlannedAmount, date as Date, renewal_date as RenewalDate, budget_period_id as BudgetPeriodId, category_id as CategoryId, payment_method_id as PaymentMethodId, transaction_frequency_id as TransactionFrequencyId, transaction_type_id as TransactionTypeId, is_paid as IsPaid, paid_date as PaidDate, fixed_expense_id as FixedExpenseId, plaid_transaction_id as PlaidTransactionId, plaid_item_id as PlaidItemId, is_excluded as IsExcluded, flow as Flow, installment_fixed_expense_id as InstallmentFixedExpenseId, plaid_pfc_primary as PlaidPfcPrimary, plaid_pfc_detailed as PlaidPfcDetailed, plaid_reference_number as PlaidReferenceNumber, plaid_ppd_id as PlaidPpdId, fixed_expense_paid_off_early as FixedExpensePaidOffEarly, period_overridden as PeriodOverridden";

    public const string FixedExpense = "id as Id, budget_profile_id as BudgetProfileId, name as Name, planned_amount as PlannedAmount, category_id as CategoryId, flow as Flow, payment_method_id as PaymentMethodId, day_of_month as DayOfMonth, is_active as IsActive, created_at as CreatedAt, interval_months as IntervalMonths, anchor_date as AnchorDate, frequency_unit as FrequencyUnit, interval_weeks as IntervalWeeks, day_of_week as DayOfWeek, end_date as EndDate, total_payments as TotalPayments, is_installment_plan as IsInstallmentPlan, paid_off_date as PaidOffDate";

    public const string BudgetProfile = "id as Id, user_id as UserId, name as Name, cycle as Cycle, country_code as CountryCode, auto_update_planned_amount as AutoUpdatePlannedAmount, period_mode as PeriodMode, period_close_day as PeriodCloseDay, created_at as CreatedAt";

    public const string BudgetPerson = "id as Id, budget_profile_id as BudgetProfileId, user_name as UserName, user_id as UserId, is_active as IsActive, color as Color, role as Role, plan_chart_type as PlanChartType, overview_chart_type as OverviewChartType, manual_match_review_enabled as ManualMatchReviewEnabled, focused_view_enabled as FocusedViewEnabled";

    public const string BudgetPeriod = "id as Id, budget_profile_id as BudgetProfileId, start_date as StartDate, end_date as EndDate, is_archived as IsArchived, end_confirmed as EndConfirmed, created_at as CreatedAt";

    public const string IncomeSource = "id as Id, budget_profile_id as BudgetProfileId, budget_person_id as BudgetPersonId, name as Name, income_type as IncomeType, default_amount as DefaultAmount, recurring as Recurring, payment_frequency as PaymentFrequency, before_tax as BeforeTax, anchor_date as AnchorDate, early_arrival_tolerance_days as EarlyArrivalToleranceDays, effective_from as EffectiveFrom, effective_to as EffectiveTo, adjust_for_weekends as AdjustForWeekends, starts_period as StartsPeriod, created_at as CreatedAt";

    public const string IncomeEntry = "id as Id, budget_period_id as BudgetPeriodId, income_source_id as IncomeSourceId, budget_person_id as BudgetPersonId, name as Name, amount as Amount, created_at as CreatedAt";

    public const string SavingsSource = "id as Id, budget_profile_id as BudgetProfileId, budget_person_id as BudgetPersonId, name as Name, amount as Amount, frequency as Frequency, is_tax_reserve as IsTaxReserve, federal_amount as FederalAmount, state_amount as StateAmount, payment_method_id as PaymentMethodId, payment_days as PaymentDays, created_at as CreatedAt";

    /// <summary>For a query over <c>category c</c> left-joined to <c>user_category_color u</c>: the caller's own colour wins.</summary>
    public const string CategoryForUser = "c.id as Id, c.name as Name, c.type_id as TypeId, c.is_system as IsSystem, c.user_id as UserId, coalesce(u.color, c.color) as Color, c.system_key as SystemKey, c.is_active as IsActive";
    public const string Category = "id as Id, name as Name, type_id as TypeId, is_system as IsSystem, user_id as UserId, color as Color, system_key as SystemKey, is_active as IsActive";

    public const string PaymentMethod = "id as Id, name as Name, payment_type_id as PaymentTypeId, user_id as UserId, budget_person_id as BudgetPersonId, color as Color, alias as Alias, is_active as IsActive, plaid_account_id as PlaidAccountId, plaid_item_id as PlaidItemId, balance_owed as BalanceOwed, balance_as_of as BalanceAsOf, balance_source as BalanceSource";
}
