using Dapper;
using WellSpent.Application.FixedExpenses;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Infrastructure.Persistence;

public sealed class FixedExpenseRepository(NpgsqlDataSource dataSource) : IFixedExpenseRepository
{
    private const string Cols = SqlColumns.FixedExpense;
    private const string TxCols = SqlColumns.Transaction;

    // The bill follows its template's flow when given; otherwise an amount change re-signs spend/refund only.
    private const string FlowOnAmountChange = "coalesce(@flow, transaction_flow_on_amount(flow, amount, @amount))";

    // This bill's rows in the profile's open (latest) period only. A plan edit must never reach into an earlier period.
    private const string InCurrentPeriod =
        "fixed_expense_id = @fixedExpenseId and exists (select 1 from current_budget_period c " +
        "where c.budget_period_id = transaction.budget_period_id and c.budget_profile_id = @budgetProfileId)";

    private const string CreateSql =
        "insert into fixed_expense (budget_profile_id, name, planned_amount, category_id, flow, payment_method_id, day_of_month, is_active, interval_months, " +
        "anchor_date, frequency_unit, interval_weeks, day_of_week, end_date, total_payments, is_installment_plan, paid_off_date) " +
        "values (@budgetProfileId, @name, @plannedAmount, @categoryId, coalesce(@flow, 'spend'), @paymentMethodId, @dayOfMonth, @isActive, @intervalMonths, " +
        "@anchorDate, @frequencyUnit, @intervalWeeks, @dayOfWeek, @endDate, @totalPayments, @isInstallmentPlan, @paidOffDate) returning " + Cols;
    private const string ByIdSql = "select " + Cols + " from fixed_expense where id = @id";
    private const string ListSql =
        "select " + Cols + " from fixed_expense f where budget_profile_id = @budgetProfileId and is_active and (@focusedPersonId::int is null or payment_method_id is null " +
        "or exists (select 1 from payment_methods pm where pm.id = f.payment_method_id and (pm.budget_person_id is null or pm.budget_person_id = @focusedPersonId))) order by name";
    private const string UpdateSql =
        "update fixed_expense set name = @name, planned_amount = @plannedAmount, category_id = @categoryId, flow = coalesce(@flow, flow), payment_method_id = @paymentMethodId, " +
        "day_of_month = @dayOfMonth, interval_months = @intervalMonths, anchor_date = @anchorDate, frequency_unit = @frequencyUnit, interval_weeks = @intervalWeeks, " +
        "day_of_week = @dayOfWeek, end_date = @endDate, total_payments = @totalPayments where id = @id and budget_profile_id = @budgetProfileId returning " + Cols;
    private const string UpdateFromPaymentSql =
        "update fixed_expense set planned_amount = @plannedAmount, day_of_month = @dayOfMonth, day_of_week = @dayOfWeek, anchor_date = @anchorDate where id = @id";
    private const string DeactivateSql = "update fixed_expense set is_active = false where id = @id and budget_profile_id = @budgetProfileId";
    private const string SetPaidOffSql = "update fixed_expense set is_active = false, paid_off_date = @paidOffDate where id = @id and budget_profile_id = @budgetProfileId";
    private const string SumPaidSql = "select coalesce(sum(amount), 0) from transaction where fixed_expense_id = @fixedExpenseId and is_paid";
    private const string HasOnDateSql = "select exists (select 1 from transaction where fixed_expense_id = @fixedExpenseId and date = @targetDate)";
    private const string GetTxSql = "select " + TxCols + " from transaction where " + InCurrentPeriod + " order by is_paid, date desc limit 1";
    private const string UnpaidIdsSql = "select id from transaction where " + InCurrentPeriod + " and not is_paid";
    private const string DeleteUnpaidSql = "delete from transaction where " + InCurrentPeriod + " and not is_paid";
    private const string UpdateUnpaidSql =
        "update transaction set name = @name, planned_amount = @amount, flow = " + FlowOnAmountChange + ", amount = @amount, category_id = @categoryId, payment_method_id = @paymentMethodId, date = @date " +
        "where id = (select id from transaction where " + InCurrentPeriod + " and not is_paid limit 1)";
    private const string UpdatePaidSql =
        "update transaction set name = @name, category_id = @categoryId, payment_method_id = @paymentMethodId, flow = coalesce(@flow, flow) " +
        "where id = (select id from transaction where " + InCurrentPeriod + " and is_paid limit 1)";
    private const string UnpaidInPeriodSql =
        "select " + TxCols + " from transaction where fixed_expense_id = @fixedExpenseId and not is_paid and budget_period_id = @budgetPeriodId";
    private const string AnyInPeriodSql =
        "select " + TxCols + " from transaction where fixed_expense_id = @fixedExpenseId and budget_period_id = @budgetPeriodId";

    public async Task<FixedExpense> CreateAsync(FixedExpense fixedExpense, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<FixedExpense>(CreateSql, new
        {
            budgetProfileId = fixedExpense.BudgetProfileId, name = fixedExpense.Name, plannedAmount = fixedExpense.PlannedAmount,
            categoryId = fixedExpense.CategoryId, flow = fixedExpense.Flow, paymentMethodId = fixedExpense.PaymentMethodId,
            dayOfMonth = fixedExpense.DayOfMonth, isActive = fixedExpense.IsActive, intervalMonths = fixedExpense.IntervalMonths,
            anchorDate = fixedExpense.AnchorDate, frequencyUnit = fixedExpense.FrequencyUnit, intervalWeeks = fixedExpense.IntervalWeeks,
            dayOfWeek = fixedExpense.DayOfWeek, endDate = fixedExpense.EndDate, totalPayments = fixedExpense.TotalPayments,
            isInstallmentPlan = fixedExpense.IsInstallmentPlan, paidOffDate = fixedExpense.PaidOffDate,
        });
    }

    public async Task<FixedExpense> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<FixedExpense>(ByIdSql, new { id }) ?? throw new NotFoundException("fixed_expense", id.ToString());
    }

    public async Task<List<FixedExpense>> ListAsync(Guid budgetProfileId, CancellationToken ct, int? focusedPersonId = null)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<FixedExpense>(ListSql, new { budgetProfileId, focusedPersonId })).AsList();
    }

    public async Task<FixedExpense> UpdateAsync(FixedExpense fixedExpense, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<FixedExpense>(UpdateSql, new
        {
            id = fixedExpense.Id, budgetProfileId = fixedExpense.BudgetProfileId, name = fixedExpense.Name, plannedAmount = fixedExpense.PlannedAmount,
            categoryId = fixedExpense.CategoryId, flow = fixedExpense.Flow, paymentMethodId = fixedExpense.PaymentMethodId,
            dayOfMonth = fixedExpense.DayOfMonth, intervalMonths = fixedExpense.IntervalMonths, anchorDate = fixedExpense.AnchorDate,
            frequencyUnit = fixedExpense.FrequencyUnit, intervalWeeks = fixedExpense.IntervalWeeks, dayOfWeek = fixedExpense.DayOfWeek,
            endDate = fixedExpense.EndDate, totalPayments = fixedExpense.TotalPayments,
        }) ?? throw new NotFoundException("fixed_expense", fixedExpense.Id.ToString());
    }

    public async Task UpdateFromPaymentAsync(Guid id, decimal plannedAmount, int dayOfMonth, int dayOfWeek, DateOnly? anchorDate, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(UpdateFromPaymentSql, new { id, plannedAmount, dayOfMonth, dayOfWeek = (short)dayOfWeek, anchorDate });
    }

    public async Task DeactivateAsync(Guid id, Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeactivateSql, new { id, budgetProfileId });
    }

    public async Task SetPaidOffAsync(Guid id, Guid budgetProfileId, DateOnly paidOffDate, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(SetPaidOffSql, new { id, budgetProfileId, paidOffDate });
    }

    public async Task<decimal> SumPaidAmountAsync(Guid fixedExpenseId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<decimal>(SumPaidSql, new { fixedExpenseId });
    }

    public async Task<bool> HasTransactionOnDateAsync(Guid fixedExpenseId, DateOnly targetDate, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<bool>(HasOnDateSql, new { fixedExpenseId, targetDate });
    }

    public async Task<Transaction?> GetTransactionAsync(Guid fixedExpenseId, Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Transaction>(GetTxSql, new { fixedExpenseId, budgetProfileId });
    }

    public async Task<List<Guid>> ListUnpaidTransactionIdsAsync(Guid fixedExpenseId, Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Guid>(UnpaidIdsSql, new { fixedExpenseId, budgetProfileId })).AsList();
    }

    public async Task DeleteUnpaidTransactionsAsync(Guid fixedExpenseId, Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteUnpaidSql, new { fixedExpenseId, budgetProfileId });
    }

    public async Task UpdateTransactionFromFixedExpenseAsync(
        Guid fixedExpenseId, Guid budgetProfileId, string name, decimal plannedAmount,
        int? categoryId, Guid? paymentMethodId, DateOnly date, CancellationToken ct, string? flow = null)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(UpdateUnpaidSql, new { fixedExpenseId, budgetProfileId, name, amount = plannedAmount, categoryId, paymentMethodId, date, flow });
    }

    public async Task UpdatePaidTransactionFromFixedExpenseAsync(
        Guid fixedExpenseId, Guid budgetProfileId, string name, int? categoryId, Guid? paymentMethodId, CancellationToken ct, string? flow = null)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(UpdatePaidSql, new { fixedExpenseId, budgetProfileId, name, categoryId, paymentMethodId, flow });
    }

    public async Task<Transaction?> GetUnpaidTransactionInPeriodAsync(Guid fixedExpenseId, Guid budgetPeriodId, DateOnly? targetDate, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var candidates = (await conn.QueryAsync<Transaction>(UnpaidInPeriodSql, new { fixedExpenseId, budgetPeriodId })).AsList();
        return FixedExpenseOccurrenceMatching.ClosestTo(candidates, targetDate);
    }

    public async Task<Transaction?> GetTransactionInPeriodAsync(Guid fixedExpenseId, Guid budgetPeriodId, DateOnly? targetDate, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var candidates = (await conn.QueryAsync<Transaction>(AnyInPeriodSql, new { fixedExpenseId, budgetPeriodId })).AsList();
        return FixedExpenseOccurrenceMatching.ClosestTo(candidates, targetDate);
    }
}
