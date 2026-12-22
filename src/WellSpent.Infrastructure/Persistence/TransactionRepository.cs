using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Infrastructure.Persistence;

public sealed class TransactionRepository(NpgsqlDataSource dataSource) : ITransactionRepository
{
    private const string TxCols = SqlColumns.Transaction;
    private const string CatCols = SqlColumns.Category;
    private const string PmCols = SqlColumns.PaymentMethod;

    // An amount change re-signs spend/refund only; every other flow is kept (issue #119).
    private const string FlowOnAmount = "transaction_flow_on_amount(flow, amount, @amount)";

    private const string TxByIdSql = "select " + TxCols + " from transaction where id = @id";
    private const string ListTxSql =
        "select " + TxCols + " from transaction t where budget_period_id = @budgetPeriodId and (@categoryId::int is null or category_id = @categoryId) " +
        "and (@transactionTypeId::int is null or transaction_type_id = @transactionTypeId) and (@focusedPersonId::int is null or payment_method_id is null " +
        "or exists (select 1 from payment_methods pm where pm.id = t.payment_method_id and (pm.budget_person_id is null or pm.budget_person_id = @focusedPersonId))) " +
        "order by date desc";
    private const string CreateTxSql =
        "insert into transaction (id, name, amount, planned_amount, date, renewal_date, budget_period_id, category_id, payment_method_id, transaction_frequency_id, " +
        "transaction_type_id, is_paid, paid_date, fixed_expense_id, plaid_transaction_id, plaid_item_id, is_excluded, flow, installment_fixed_expense_id, plaid_pfc_primary, " +
        "plaid_pfc_detailed, plaid_reference_number, plaid_ppd_id, fixed_expense_paid_off_early, period_overridden) " +
        "values (coalesce(nullif(@id, '00000000-0000-0000-0000-000000000000'::uuid), gen_random_uuid()), @name, @amount, @plannedAmount, @date, @renewalDate, @budgetPeriodId, " +
        "@categoryId, @paymentMethodId, @transactionFrequencyId, @transactionTypeId, @isPaid, @paidDate, @fixedExpenseId, @plaidTransactionId, @plaidItemId, @isExcluded, " +
        "coalesce(@flow, transaction_flow_by_sign(@amount)), @installmentFixedExpenseId, @plaidPfcPrimary, @plaidPfcDetailed, @plaidReferenceNumber, " +
        "@plaidPpdId, @fixedExpensePaidOffEarly, @periodOverridden) returning " + TxCols;
    private const string UpdateTxSql =
        "update transaction set name = @name, planned_amount = @plannedAmount, date = @date, category_id = @categoryId, payment_method_id = @paymentMethodId, " +
        "transaction_frequency_id = @transactionFrequencyId, transaction_type_id = @transactionTypeId, " +
        "flow = coalesce(@flow, " + FlowOnAmount + "), amount = @amount where id = @id returning " + TxCols;
    // A transaction with no period at all matches a null period, the way EF's null-safe equality did.
    private const string DeleteTxSql = "delete from transaction where id = @id and budget_period_id is not distinct from @budgetPeriodId::uuid";
    private const string RestoreExcludedSql =
        "update transaction t set is_excluded = false where is_excluded and exists (select 1 from transaction_review r where r.transaction_id = t.id " +
        "and r.status = 'confirmed' and r.matched_transaction_id = any(@ids))";
    private const string ByPlaidIdSql = "select " + TxCols + " from transaction where plaid_transaction_id = @plaidTransactionId";
    private const string ExistsPlaidSql = "select exists (select 1 from transaction where plaid_transaction_id = @plaidTransactionId)";
    private const string UpdateFromPlaidSql =
        "update transaction set name = @name, flow = " + FlowOnAmount + ", amount = @amount where plaid_transaction_id = @plaidTransactionId";
    private const string DeleteByPlaidSql = "delete from transaction where plaid_transaction_id = @plaidTransactionId";
    private const string RepointSql =
        "update transaction set plaid_transaction_id = @newPlaidTransactionId, plaid_item_id = coalesce(@plaidItemId, plaid_item_id), name = @name, " +
        "flow = " + FlowOnAmount + ", amount = @amount, date = @date where plaid_transaction_id = @oldPlaidTransactionId returning " + TxCols;
    private const string MarkPaidSql =
        "update transaction set is_paid = true, paid_date = @paidDate, flow = " + FlowOnAmount + ", amount = @amount " +
        "where id = @id and budget_period_id = @budgetPeriodId returning " + TxCols;
    private const string UnmarkPaidSql =
        "update transaction set is_paid = false, paid_date = null, " +
        "flow = transaction_flow_on_amount(flow, amount, planned_amount), " +
        "amount = planned_amount where id = @id and budget_period_id = @budgetPeriodId returning " + TxCols;
    private const string SetInstallmentSql =
        "update transaction set is_excluded = true, installment_fixed_expense_id = @installmentFixedExpenseId where id = @id and budget_period_id = @budgetPeriodId returning " + TxCols;
    private const string ClearInstallmentSql =
        "update transaction set is_excluded = false, installment_fixed_expense_id = null where id = @id and budget_period_id = @budgetPeriodId returning " + TxCols;
    private const string ByFixedExpenseSql = "select " + TxCols + " from transaction where fixed_expense_id = @fixedExpenseId";
    private const string DeleteByFixedExpenseSql = "delete from transaction where fixed_expense_id = @fixedExpenseId";
    private const string SetExcludedSql = "update transaction set is_excluded = @excluded where id = @id and budget_period_id = @budgetPeriodId returning " + TxCols;
    private const string PaidOffEarlySql = "update transaction set fixed_expense_paid_off_early = true where id = @id";
    private const string MismatchedSql =
        "select t.id as TransactionId, t.date as Date, t.budget_period_id as CurrentBudgetPeriodId, p.budget_profile_id as BudgetProfileId " +
        "from transaction t left join budget_period p on p.id = t.budget_period_id where not t.period_overridden " +
        "and (t.budget_period_id is null or p.id is null or t.date is null or t.date < p.start_date or t.date > p.end_date)";
    private const string TransferCandidatesSql =
        "select " + TxCols + " from transaction t where flow = 'transfer' and not is_excluded and amount = @amount and date >= @from and date <= @to " +
        "and exists (select 1 from budget_period p where p.id = t.budget_period_id and p.budget_profile_id = @budgetProfileId)";
    private const string PlaidKeysSql =
        "select plaid_transaction_id as PlaidTransactionId, date as Date, amount as Amount, coalesce(name, '') as Name from transaction " +
        "where payment_method_id = @paymentMethodId and plaid_transaction_id is not null and date is not null";
    private const string BalanceRowsSql =
        "select " + TxCols + " from transaction where payment_method_id = any(@ids) and date is not null and date >= @since";
    private const string SetFlowSql = "update transaction set flow = @flow where id = @id";
    private const string ReassignSql = "update transaction set budget_period_id = @budgetPeriodId where id = @id";
    private const string PeriodOverrideSql =
        "update transaction set budget_period_id = @newBudgetPeriodId, period_overridden = true where id = @id and budget_period_id = @fromBudgetPeriodId returning " + TxCols;

    private const string CategoryByIdSql = "select " + CatCols + " from category where id = @id";
    private const string UserColorJoin = " from category c left join user_category_color u on u.category_id = c.id and u.user_id = @userId ";
    private const string ListCategoriesSql = "select " + SqlColumns.CategoryForUser + UserColorJoin + "where c.is_active and (c.user_id = @userId or c.user_id is null) order by c.name";
    private const string SystemCategoriesSql = "select system_key as SystemKey, id as Id from category where is_system and system_key is not null";
    // Everything the user can pick, plus any category already used on this budget's transactions or bills (even if since hidden).
    private const string BudgetCategoriesSql =
        "select " + SqlColumns.CategoryForUser + UserColorJoin + "where (c.user_id = @userId and c.is_active) or c.user_id is null " +
        "or c.id in (select t.category_id from transaction t join budget_period bp on t.budget_period_id = bp.id where bp.budget_profile_id = @budgetProfileId and t.category_id is not null) " +
        "or c.id in (select fe.category_id from fixed_expense fe where fe.budget_profile_id = @budgetProfileId and fe.category_id is not null) order by c.name";
    private const string CreateCategorySql =
        "insert into category (name, user_id, color, type_id) values (@name, @userId, @color, (select id from category_type where name = 'Expense')) returning " + CatCols;
    private const string UpdateCategorySql =
        "update category set name = @name, color = @color where id = @id and user_id = @userId and not is_system returning " + CatCols;
    // Stored per user: the shared row is only the default.
    private const string UpdateSystemCategoryColorSql =
        "with up as (insert into user_category_color (user_id, category_id, color) select @userId, c.id, @color from category c where c.id = @id and c.is_system " +
        "on conflict (user_id, category_id) do update set color = excluded.color returning category_id, color) " +
        "select c.id as Id, c.name as Name, c.type_id as TypeId, c.is_system as IsSystem, c.user_id as UserId, up.color as Color, c.system_key as SystemKey, c.is_active as IsActive " +
        "from category c join up on up.category_id = c.id";
    private const string DeleteCategorySql = "call delete_category_and_reassign(@id, @userId, @replacementId)";

    private const string PmByIdSql = "select " + PmCols + " from payment_methods where id = @id";
    private const string ListPmSql =
        "select " + PmCols + " from payment_methods m where is_active and exists (select 1 from budget_to_profile_mapping p where p.id = m.budget_person_id and p.budget_profile_id = @budgetProfileId) order by name";
    private const string CreatePmSql =
        "insert into payment_methods (name, payment_type_id, user_id, budget_person_id, color, alias, is_active, plaid_account_id, plaid_item_id, balance_owed, balance_as_of, balance_source) " +
        "values (@name, @paymentTypeId, @userId, @budgetPersonId, @color, @alias, @isActive, @plaidAccountId, @plaidItemId, @balanceOwed, @balanceAsOf, @balanceSource) returning " + PmCols;
    private const string UpdatePmSql = "update payment_methods set name = @name, color = @color, alias = @alias where id = @id returning " + PmCols;
    private const string DeletePmSql = "call delete_payment_method_and_reassign(@id, @replacementId, @budgetProfileId)";
    private const string PmByPlaidAccountSql = "select " + PmCols + " from payment_methods where plaid_account_id = @plaidAccountId and is_active";
    private const string PmByUserAndNameSql = "select " + PmCols + " from payment_methods where user_id = @userId and name = @name and is_active";
    private const string SetBalanceSql =
        "update payment_methods set balance_owed = @owed, balance_as_of = @asOf, balance_source = @source where id = @id";
    private const string SetPlaidAccountSql = "update payment_methods set plaid_account_id = @plaidAccountId where id = @id";
    private const string PmByPlaidItemSql = "select " + PmCols + " from payment_methods where plaid_item_id = @plaidItemId and is_active";
    private const string DeactivatePmSql = "call deactivate_payment_method(@id)";

    internal sealed class PlaidKeyRow
    {
        public string PlaidTransactionId { get; set; } = "";
        public DateOnly Date { get; set; }
        public decimal Amount { get; set; }
        public string Name { get; set; } = "";
    }

    internal sealed class MismatchRow
    {
        public Guid TransactionId { get; set; }
        public DateOnly? Date { get; set; }
        public Guid? CurrentBudgetPeriodId { get; set; }
        public Guid? BudgetProfileId { get; set; }
    }

    internal sealed class SystemCategoryRow
    {
        public string SystemKey { get; set; } = "";
        public int Id { get; set; }
    }

    // ── Transactions ─────────────────────────────────────────────────────────

    public async Task<Transaction> GetTransactionAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Transaction>(TxByIdSql, new { id }) ?? throw new NotFoundException("transaction", id.ToString());
    }

    public async Task<List<Transaction>> ListTransactionsAsync(
        Guid budgetPeriodId, int? categoryId, int? transactionTypeId, int? focusedPersonId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Transaction>(ListTxSql, new { budgetPeriodId, categoryId, transactionTypeId, focusedPersonId })).AsList();
    }

    public async Task<Transaction> CreateTransactionAsync(Transaction t, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<Transaction>(CreateTxSql, new
        {
            id = t.Id, name = t.Name, amount = t.Amount, plannedAmount = t.PlannedAmount, date = t.Date, renewalDate = t.RenewalDate,
            budgetPeriodId = t.BudgetPeriodId, categoryId = t.CategoryId, paymentMethodId = t.PaymentMethodId,
            transactionFrequencyId = t.TransactionFrequencyId, transactionTypeId = t.TransactionTypeId, isPaid = t.IsPaid, paidDate = t.PaidDate,
            fixedExpenseId = t.FixedExpenseId, plaidTransactionId = t.PlaidTransactionId, plaidItemId = t.PlaidItemId, isExcluded = t.IsExcluded,
            flow = t.Flow, installmentFixedExpenseId = t.InstallmentFixedExpenseId, plaidPfcPrimary = t.PlaidPfcPrimary,
            plaidPfcDetailed = t.PlaidPfcDetailed, plaidReferenceNumber = t.PlaidReferenceNumber, plaidPpdId = t.PlaidPpdId,
            fixedExpensePaidOffEarly = t.FixedExpensePaidOffEarly, periodOverridden = t.PeriodOverridden,
        });
    }

    public async Task<Transaction> UpdateTransactionAsync(Transaction t, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Transaction>(UpdateTxSql, new
        {
            id = t.Id, name = t.Name, amount = t.Amount, plannedAmount = t.PlannedAmount, date = t.Date, categoryId = t.CategoryId,
            paymentMethodId = t.PaymentMethodId, transactionFrequencyId = t.TransactionFrequencyId, transactionTypeId = t.TransactionTypeId, flow = t.Flow,
        }) ?? throw new NotFoundException("transaction", t.Id.ToString());
    }

    public async Task DeleteTransactionAsync(Guid id, Guid? budgetPeriodId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteTxSql, new { id, budgetPeriodId });
    }

    public async Task<int> RestoreExcludedImportsMatchedToAsync(IReadOnlyCollection<Guid> matchedTransactionIds, CancellationToken ct)
    {
        if (matchedTransactionIds.Count == 0) return 0;
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteAsync(RestoreExcludedSql, new { ids = matchedTransactionIds.ToArray() });
    }

    public async Task<Transaction?> GetTransactionByPlaidIdAsync(string plaidTransactionId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Transaction>(ByPlaidIdSql, new { plaidTransactionId });
    }

    public async Task<bool> ExistsTransactionByPlaidIdAsync(string plaidTransactionId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<bool>(ExistsPlaidSql, new { plaidTransactionId });
    }

    public async Task UpdateTransactionFromPlaidAsync(string plaidTransactionId, string name, decimal amount, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(UpdateFromPlaidSql, new { plaidTransactionId, name, amount });
    }

    public async Task DeleteTransactionByPlaidIdAsync(string plaidTransactionId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteByPlaidSql, new { plaidTransactionId });
    }

    // A repoint without a known link keeps the one the row had.
    public async Task<Transaction> RepointTransactionPlaidIdAsync(
        string oldPlaidTransactionId, string newPlaidTransactionId, string name, decimal amount, DateOnly date, Guid? plaidItemId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Transaction>(RepointSql, new { oldPlaidTransactionId, newPlaidTransactionId, name, amount, date, plaidItemId })
            ?? throw new NotFoundException("transaction", oldPlaidTransactionId);
    }

    public async Task<Transaction> MarkTransactionAsPaidAsync(Guid id, Guid budgetPeriodId, decimal amount, DateOnly paidDate, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Transaction>(MarkPaidSql, new { id, budgetPeriodId, amount, paidDate })
            ?? throw new NotFoundException("transaction", id.ToString());
    }

    public async Task<Transaction> UnmarkTransactionAsPaidAsync(Guid id, Guid budgetPeriodId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Transaction>(UnmarkPaidSql, new { id, budgetPeriodId }) ?? throw new NotFoundException("transaction", id.ToString());
    }

    public async Task<Transaction> SetInstallmentPlanAsync(Guid id, Guid budgetPeriodId, Guid installmentFixedExpenseId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Transaction>(SetInstallmentSql, new { id, budgetPeriodId, installmentFixedExpenseId })
            ?? throw new NotFoundException("transaction", id.ToString());
    }

    public async Task<Transaction> ClearInstallmentPlanAsync(Guid id, Guid budgetPeriodId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Transaction>(ClearInstallmentSql, new { id, budgetPeriodId }) ?? throw new NotFoundException("transaction", id.ToString());
    }

    public async Task<List<Transaction>> ListByFixedExpenseAsync(Guid fixedExpenseId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Transaction>(ByFixedExpenseSql, new { fixedExpenseId })).AsList();
    }

    public async Task DeleteByFixedExpenseAsync(Guid fixedExpenseId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteByFixedExpenseSql, new { fixedExpenseId });
    }

    public async Task<Transaction> SetTransactionExcludedAsync(Guid id, Guid budgetPeriodId, bool excluded, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Transaction>(SetExcludedSql, new { id, budgetPeriodId, excluded }) ?? throw new NotFoundException("transaction", id.ToString());
    }

    public async Task SetFixedExpensePaidOffEarlyAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(PaidOffEarlySql, new { id });
    }

    public async Task<List<MismatchedPeriodAssignmentRow>> ListMismatchedPeriodAssignmentsAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<MismatchRow>(MismatchedSql);
        return rows.Select(r => new MismatchedPeriodAssignmentRow(r.TransactionId, r.Date, r.CurrentBudgetPeriodId, r.BudgetProfileId)).ToList();
    }

    public async Task<List<Transaction>> ListTransferCandidatesAsync(Guid budgetProfileId, decimal amount, DateOnly from, DateOnly to, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Transaction>(TransferCandidatesSql, new { budgetProfileId, amount, from, to })).AsList();
    }

    public async Task<List<PlaidRowKey>> ListPlaidRowKeysAsync(Guid paymentMethodId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<PlaidKeyRow>(PlaidKeysSql, new { paymentMethodId });
        return rows.Select(r => new PlaidRowKey(r.PlaidTransactionId, r.Date, r.Amount, r.Name)).ToList();
    }

    public async Task<List<Transaction>> ListBalanceRowsAsync(IReadOnlyCollection<Guid> paymentMethodIds, DateOnly since, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Transaction>(BalanceRowsSql, new { ids = paymentMethodIds.ToArray(), since })).AsList();
    }

    public async Task SetFlowAsync(Guid transactionId, string flow, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(SetFlowSql, new { id = transactionId, flow });
    }

    public async Task ReassignPeriodAsync(Guid transactionId, Guid budgetPeriodId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(ReassignSql, new { id = transactionId, budgetPeriodId });
    }

    public async Task<Transaction> SetTransactionPeriodOverrideAsync(Guid transactionId, Guid fromBudgetPeriodId, Guid newBudgetPeriodId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Transaction>(PeriodOverrideSql, new { id = transactionId, fromBudgetPeriodId, newBudgetPeriodId })
            ?? throw new NotFoundException("transaction", transactionId.ToString());
    }

    // ── Categories ───────────────────────────────────────────────────────────

    public async Task<Category> GetCategoryAsync(int id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Category>(CategoryByIdSql, new { id }) ?? throw new NotFoundException("category", id.ToString());
    }

    public async Task<List<Category>> ListCategoriesAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Category>(ListCategoriesSql, new { userId })).AsList();
    }

    // Keyed on system_key, never name (issue #49); a key-less system row is skipped rather than falling back to its name.
    public async Task<Dictionary<string, int>> ListSystemCategoriesAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<SystemCategoryRow>(SystemCategoriesSql);
        return rows.ToDictionary(r => r.SystemKey, r => r.Id);
    }

    public async Task<List<Category>> ListCategoriesForBudgetAsync(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Category>(BudgetCategoriesSql, new { userId, budgetProfileId })).AsList();
    }

    public async Task<Category> CreateCategoryAsync(string name, Guid userId, string color, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<Category>(CreateCategorySql, new { name, userId, color });
    }

    public async Task<Category> UpdateCategoryAsync(int id, Guid userId, string name, string color, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Category>(UpdateCategorySql, new { id, userId, name, color }) ?? throw new NotFoundException("category", id.ToString());
    }

    public async Task<Category> UpdateSystemCategoryColorAsync(int id, Guid userId, string color, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Category>(UpdateSystemCategoryColorSql, new { id, userId, color }) ?? throw new NotFoundException("category", id.ToString());
    }

    public async Task DeleteCategoryAndReassignAsync(int id, Guid userId, int replacementId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteCategorySql, new { id, userId, replacementId });
    }

    // ── Payment methods ──────────────────────────────────────────────────────

    public async Task<PaymentMethod> GetPaymentMethodAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<PaymentMethodRow>(PmByIdSql, new { id }))?.ToEntity() ?? throw new NotFoundException("payment_method", id.ToString());
    }

    public async Task<List<PaymentMethod>> ListPaymentMethodsAsync(Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<PaymentMethodRow>(ListPmSql, new { budgetProfileId })).Select(r => r.ToEntity()).ToList();
    }

    public async Task<PaymentMethod> CreatePaymentMethodAsync(PaymentMethod m, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleAsync<PaymentMethodRow>(CreatePmSql, new
        {
            name = m.Name, paymentTypeId = m.PaymentTypeId, userId = m.UserId, budgetPersonId = m.BudgetPersonId, color = m.Color, alias = m.Alias,
            isActive = m.IsActive, plaidAccountId = m.PlaidAccountId, plaidItemId = m.PlaidItemId, balanceOwed = m.BalanceOwed,
            balanceAsOf = m.BalanceAsOf, balanceSource = m.BalanceSource,
        });
        return row.ToEntity();
    }

    public async Task<PaymentMethod> UpdatePaymentMethodAsync(Guid id, string name, string color, string? alias, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<PaymentMethodRow>(UpdatePmSql, new { id, name, color, alias }))?.ToEntity()
            ?? throw new NotFoundException("payment_method", id.ToString());
    }

    public async Task DeletePaymentMethodAndReassignAsync(Guid id, Guid replacementId, Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeletePmSql, new { id, replacementId, budgetProfileId });
    }

    public async Task<PaymentMethod?> GetPaymentMethodByPlaidAccountIdAsync(string plaidAccountId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<PaymentMethodRow>(PmByPlaidAccountSql, new { plaidAccountId }))?.ToEntity();
    }

    public async Task<PaymentMethod?> GetPaymentMethodByUserAndNameAsync(Guid userId, string name, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<PaymentMethodRow>(PmByUserAndNameSql, new { userId, name }))?.ToEntity();
    }

    public async Task SetPaymentMethodBalanceAsync(Guid id, decimal owed, DateTimeOffset asOf, string source, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        if (await conn.ExecuteAsync(SetBalanceSql, new { id, owed, asOf, source }) == 0)
        {
            throw new NotFoundException("payment_method", id.ToString());
        }
    }

    public async Task UpdatePaymentMethodPlaidAccountIdAsync(Guid id, string plaidAccountId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(SetPlaidAccountSql, new { id, plaidAccountId });
    }

    public async Task<List<PaymentMethod>> ListActivePaymentMethodsByPlaidItemIdAsync(Guid plaidItemId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<PaymentMethodRow>(PmByPlaidItemSql, new { plaidItemId })).Select(r => r.ToEntity()).ToList();
    }

    public async Task DeactivatePaymentMethodAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeactivatePmSql, new { id });
    }
}
