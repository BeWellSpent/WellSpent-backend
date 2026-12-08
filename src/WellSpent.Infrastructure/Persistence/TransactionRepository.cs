using Microsoft.EntityFrameworkCore;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Infrastructure.Persistence;

public sealed class TransactionRepository(WellSpentDbContext db) : ITransactionRepository
{
    /// <summary>
    /// For the tracked load-mutate-save methods below, where a concurrent
    /// write to the same row (another request's mark-paid, Plaid auto-confirm,
    /// etc.) must be detected via the xmin concurrency token rather than
    /// silently overwritten. Not used by the bulk ExecuteUpdateAsync/raw-SQL
    /// methods in this file — those have no single tracked row to conflict on.
    /// </summary>
    private Task SaveChangesCatchingConflictAsync(CancellationToken ct) =>
        ConcurrencyGuard.RunAsync(() => db.SaveChangesAsync(ct));

    // ── Transactions ─────────────────────────────────────────────────────────

    public async Task<Transaction> GetTransactionAsync(Guid id, CancellationToken ct) =>
        await db.Transactions.FirstOrDefaultAsync(t => t.Id == id, ct)
            ?? throw new NotFoundException("transaction", id.ToString());

    public async Task<List<Transaction>> ListTransactionsAsync(
        Guid budgetPeriodId, int? categoryId, int? transactionTypeId, int? focusedPersonId, CancellationToken ct)
    {
        var query = db.Transactions.Where(t => t.BudgetPeriodId == budgetPeriodId);
        if (categoryId is { } catId) query = query.Where(t => t.CategoryId == catId);
        if (transactionTypeId is { } typeId) query = query.Where(t => t.TransactionTypeId == typeId);
        if (focusedPersonId is { } personId)
        {
            query = query.Where(t =>
                t.PaymentMethodId == null ||
                db.PaymentMethods.Any(pm => pm.Id == t.PaymentMethodId && (pm.BudgetPersonId == null || pm.BudgetPersonId == personId)));
        }
        return await query.OrderByDescending(t => t.Date).ToListAsync(ct);
    }

    public async Task<Transaction> CreateTransactionAsync(Transaction transaction, CancellationToken ct)
    {
        db.Transactions.Add(transaction);
        await db.SaveChangesAsync(ct);
        return transaction;
    }

    public async Task<Transaction> UpdateTransactionAsync(Transaction transaction, CancellationToken ct)
    {
        var existing = await db.Transactions.FirstOrDefaultAsync(t => t.Id == transaction.Id, ct)
            ?? throw new NotFoundException("transaction", transaction.Id.ToString());
        existing.Name = transaction.Name;
        existing.Amount = transaction.Amount;
        existing.PlannedAmount = transaction.PlannedAmount;
        existing.Date = transaction.Date;
        existing.CategoryId = transaction.CategoryId;
        existing.PaymentMethodId = transaction.PaymentMethodId;
        existing.TransactionFrequencyId = transaction.TransactionFrequencyId;
        existing.TransactionTypeId = transaction.TransactionTypeId;
        if (transaction.Flow is not null)
        {
            existing.Flow = transaction.Flow;
            // Explicit even when unchanged, so a category change doesn't re-derive it.
            db.Entry(existing).Property(t => t.Flow).IsModified = true;
        }
        await SaveChangesCatchingConflictAsync(ct);
        return existing;
    }

    public async Task DeleteTransactionAsync(Guid id, Guid? budgetPeriodId, CancellationToken ct)
    {
        // Note: EF Core translates == against a nullable parameter using
        // C#'s null-safe equality (an "IS NULL" match), whereas Go's raw
        // parameterized `budget_period_id = NULL` never matches in Postgres.
        // A transaction with no period at all is a near-impossible edge case
        // in practice, so this minor divergence is accepted rather than
        // chased with raw SQL.
        await db.Transactions.Where(t => t.Id == id && t.BudgetPeriodId == budgetPeriodId).ExecuteDeleteAsync(ct);
    }

    public async Task<int> RestoreExcludedImportsMatchedToAsync(IReadOnlyCollection<Guid> matchedTransactionIds, CancellationToken ct)
    {
        if (matchedTransactionIds.Count == 0) return 0;
        return await db.Transactions
            .Where(t => t.IsExcluded && db.TransactionReviews.Any(r =>
                r.TransactionId == t.Id && r.Status == "confirmed" && matchedTransactionIds.Contains(r.MatchedTransactionId)))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsExcluded, false), ct);
    }

    public async Task<Transaction?> GetTransactionByPlaidIdAsync(string plaidTransactionId, CancellationToken ct) =>
        await db.Transactions.FirstOrDefaultAsync(t => t.PlaidTransactionId == plaidTransactionId, ct);

    public async Task<bool> ExistsTransactionByPlaidIdAsync(string plaidTransactionId, CancellationToken ct) =>
        await db.Transactions.AnyAsync(t => t.PlaidTransactionId == plaidTransactionId, ct);

    public async Task UpdateTransactionFromPlaidAsync(string plaidTransactionId, string name, decimal amount, CancellationToken ct)
    {
        var tx = await db.Transactions.FirstOrDefaultAsync(t => t.PlaidTransactionId == plaidTransactionId, ct);
        if (tx is null) return;
        tx.Name = name;
        tx.Amount = amount;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteTransactionByPlaidIdAsync(string plaidTransactionId, CancellationToken ct) =>
        await db.Transactions.Where(t => t.PlaidTransactionId == plaidTransactionId).ExecuteDeleteAsync(ct);

    public async Task<Transaction> RepointTransactionPlaidIdAsync(
        string oldPlaidTransactionId, string newPlaidTransactionId, string name, decimal amount, DateOnly date, Guid? plaidItemId, CancellationToken ct)
    {
        var tx = await db.Transactions.FirstOrDefaultAsync(t => t.PlaidTransactionId == oldPlaidTransactionId, ct)
            ?? throw new NotFoundException("transaction", oldPlaidTransactionId);
        tx.PlaidTransactionId = newPlaidTransactionId;
        tx.PlaidItemId = plaidItemId ?? tx.PlaidItemId; // a repoint without a known link keeps what the row had
        tx.Name = name;
        tx.Amount = amount;
        tx.Date = date;
        await SaveChangesCatchingConflictAsync(ct);
        return tx;
    }

    public async Task<Transaction> MarkTransactionAsPaidAsync(Guid id, Guid budgetPeriodId, decimal amount, DateOnly paidDate, CancellationToken ct)
    {
        var tx = await db.Transactions.FirstOrDefaultAsync(t => t.Id == id && t.BudgetPeriodId == budgetPeriodId, ct)
            ?? throw new NotFoundException("transaction", id.ToString());
        tx.IsPaid = true;
        tx.PaidDate = paidDate;
        tx.Amount = amount;
        await SaveChangesCatchingConflictAsync(ct);
        return tx;
    }

    /// <summary>A savings source's auto-created rows in the profile's open (latest) period only; earlier periods are never touched.</summary>
    private IQueryable<Transaction> SavingsSourceRowsInCurrentPeriod(Guid budgetProfileId, string name, Guid paymentMethodId, int categoryId) =>
        db.Transactions.Where(t => t.Name == name && t.PaymentMethodId == paymentMethodId && t.CategoryId == categoryId
            && db.BudgetPeriods.Any(bp => bp.Id == t.BudgetPeriodId && bp.BudgetProfileId == budgetProfileId &&
                bp.StartDate == db.BudgetPeriods.Where(x => x.BudgetProfileId == budgetProfileId).Max(x => x.StartDate)));

    public async Task<List<Guid>> ListSavingsSourceTransactionIdsAsync(Guid budgetProfileId, string name, Guid paymentMethodId, int categoryId, CancellationToken ct) =>
        await SavingsSourceRowsInCurrentPeriod(budgetProfileId, name, paymentMethodId, categoryId).Select(t => t.Id).ToListAsync(ct);

    public async Task DeleteSavingsSourceTransactionsAsync(Guid budgetProfileId, string name, Guid paymentMethodId, int categoryId, CancellationToken ct) =>
        await SavingsSourceRowsInCurrentPeriod(budgetProfileId, name, paymentMethodId, categoryId).ExecuteDeleteAsync(ct);

    public async Task<Transaction> UnmarkTransactionAsPaidAsync(Guid id, Guid budgetPeriodId, CancellationToken ct)
    {
        var tx = await db.Transactions.FirstOrDefaultAsync(t => t.Id == id && t.BudgetPeriodId == budgetPeriodId, ct)
            ?? throw new NotFoundException("transaction", id.ToString());
        tx.IsPaid = false;
        tx.PaidDate = null;
        tx.Amount = tx.PlannedAmount;
        await SaveChangesCatchingConflictAsync(ct);
        return tx;
    }

    public async Task<Transaction> SetInstallmentPlanAsync(Guid id, Guid budgetPeriodId, Guid installmentFixedExpenseId, CancellationToken ct)
    {
        var tx = await db.Transactions.FirstOrDefaultAsync(t => t.Id == id && t.BudgetPeriodId == budgetPeriodId, ct)
            ?? throw new NotFoundException("transaction", id.ToString());
        tx.IsExcluded = true;
        tx.InstallmentFixedExpenseId = installmentFixedExpenseId;
        await SaveChangesCatchingConflictAsync(ct);
        return tx;
    }

    public async Task<Transaction> ClearInstallmentPlanAsync(Guid id, Guid budgetPeriodId, CancellationToken ct)
    {
        var tx = await db.Transactions.FirstOrDefaultAsync(t => t.Id == id && t.BudgetPeriodId == budgetPeriodId, ct)
            ?? throw new NotFoundException("transaction", id.ToString());
        tx.IsExcluded = false;
        tx.InstallmentFixedExpenseId = null;
        await SaveChangesCatchingConflictAsync(ct);
        return tx;
    }

    public async Task<List<Transaction>> ListByFixedExpenseAsync(Guid fixedExpenseId, CancellationToken ct) =>
        await db.Transactions.Where(t => t.FixedExpenseId == fixedExpenseId).ToListAsync(ct);

    public async Task DeleteByFixedExpenseAsync(Guid fixedExpenseId, CancellationToken ct)
    {
        await db.Transactions.Where(t => t.FixedExpenseId == fixedExpenseId).ExecuteDeleteAsync(ct);
    }

    public async Task<Transaction> SetTransactionExcludedAsync(Guid id, Guid budgetPeriodId, bool excluded, CancellationToken ct)
    {
        var tx = await db.Transactions.FirstOrDefaultAsync(t => t.Id == id && t.BudgetPeriodId == budgetPeriodId, ct)
            ?? throw new NotFoundException("transaction", id.ToString());
        tx.IsExcluded = excluded;
        await SaveChangesCatchingConflictAsync(ct);
        return tx;
    }

    public async Task SetFixedExpensePaidOffEarlyAsync(Guid id, CancellationToken ct) =>
        await db.Transactions.Where(t => t.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.FixedExpensePaidOffEarly, true), ct);

    public async Task<List<MismatchedPeriodAssignmentRow>> ListMismatchedPeriodAssignmentsAsync(CancellationToken ct) =>
        await (
            from t in db.Transactions
            where !t.PeriodOverridden
            join p in db.BudgetPeriods on t.BudgetPeriodId equals p.Id into periods
            from p in periods.DefaultIfEmpty()
            where t.BudgetPeriodId == null || p == null || t.Date == null || t.Date < p.StartDate || t.Date > p.EndDate
            select new MismatchedPeriodAssignmentRow(t.Id, t.Date, t.BudgetPeriodId, p == null ? (Guid?)null : p.BudgetProfileId)
        ).ToListAsync(ct);

    public async Task<List<Transaction>> ListTransferCandidatesAsync(Guid budgetProfileId, decimal amount, DateOnly from, DateOnly to, CancellationToken ct) =>
        await db.Transactions
            .Where(t => t.Flow == TransactionFlow.Transfer && !t.IsExcluded && t.Amount == amount && t.Date >= from && t.Date <= to
                && db.BudgetPeriods.Any(p => p.Id == t.BudgetPeriodId && p.BudgetProfileId == budgetProfileId))
            .ToListAsync(ct);

    public async Task<List<PlaidRowKey>> ListPlaidRowKeysAsync(Guid paymentMethodId, CancellationToken ct) =>
        await db.Transactions.AsNoTracking()
            .Where(t => t.PaymentMethodId == paymentMethodId && t.PlaidTransactionId != null && t.Date != null)
            .Select(t => new PlaidRowKey(t.PlaidTransactionId!, t.Date!.Value, t.Amount, t.Name ?? ""))
            .ToListAsync(ct);

    public async Task<List<Transaction>> ListBalanceRowsAsync(IReadOnlyCollection<Guid> paymentMethodIds, DateOnly since, CancellationToken ct) =>
        await db.Transactions.AsNoTracking()
            .Where(t => t.PaymentMethodId != null && paymentMethodIds.Contains(t.PaymentMethodId.Value) && t.Date != null && t.Date >= since)
            .ToListAsync(ct);

    public async Task SetFlowAsync(Guid transactionId, string flow, CancellationToken ct) =>
        await db.Transactions.Where(t => t.Id == transactionId).ExecuteUpdateAsync(s => s.SetProperty(t => t.Flow, flow), ct);

    public async Task ReassignPeriodAsync(Guid transactionId, Guid budgetPeriodId, CancellationToken ct) =>
        await db.Transactions.Where(t => t.Id == transactionId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.BudgetPeriodId, budgetPeriodId), ct);

    public async Task<Transaction> SetTransactionPeriodOverrideAsync(Guid transactionId, Guid newBudgetPeriodId, CancellationToken ct)
    {
        var tx = await db.Transactions.FirstOrDefaultAsync(t => t.Id == transactionId, ct)
            ?? throw new NotFoundException("transaction", transactionId.ToString());
        tx.BudgetPeriodId = newBudgetPeriodId;
        tx.PeriodOverridden = true;
        await SaveChangesCatchingConflictAsync(ct);
        return tx;
    }

    // ── Categories ───────────────────────────────────────────────────────────

    public async Task<Category> GetCategoryAsync(int id, CancellationToken ct) =>
        await db.Categories.FirstOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new NotFoundException("category", id.ToString());

    public async Task<List<Category>> ListCategoriesAsync(Guid userId, CancellationToken ct) =>
        await db.Categories
            .Where(c => c.IsActive && (c.UserId == userId || c.UserId == null))
            .OrderBy(c => c.Name)
            .ToListAsync(ct);

    // Keyed on system_key, never name (issue #49) — a system category with no
    // key (a pre-migration-000054 row that somehow missed backfill) is
    // skipped rather than falling back to its name, so a gap stays silent
    // rather than hiding behind a lookup that happens to still work in
    // English.
    public async Task<Dictionary<string, int>> ListSystemCategoriesAsync(CancellationToken ct) =>
        await db.Categories
            .Where(c => c.IsSystem && c.SystemKey != null)
            .ToDictionaryAsync(c => c.SystemKey!, c => c.Id, ct);

    public async Task<List<Category>> ListCategoriesForBudgetAsync(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        var ids = await db.Database.SqlQuery<int>(
            $"""
            SELECT DISTINCT c.id AS "Value"
            FROM category c
            WHERE (c.user_id = {userId} AND c.is_active = TRUE)
               OR c.user_id IS NULL
               OR c.id IN (
                 SELECT DISTINCT t.category_id FROM transaction t
                 JOIN budget_period bp ON t.budget_period_id = bp.id
                 WHERE bp.budget_profile_id = {budgetProfileId} AND t.category_id IS NOT NULL
               )
               OR c.id IN (
                 SELECT DISTINCT fe.category_id FROM fixed_expense fe
                 WHERE fe.budget_profile_id = {budgetProfileId} AND fe.category_id IS NOT NULL
               )
            """).ToListAsync(ct);

        return await db.Categories.Where(c => ids.Contains(c.Id)).OrderBy(c => c.Name).ToListAsync(ct);
    }

    public async Task<Category> CreateCategoryAsync(string name, Guid userId, string color, CancellationToken ct)
    {
        var expenseTypeId = await db.Database.SqlQuery<int>(
            $"""SELECT id AS "Value" FROM category_type WHERE name = 'Expense'""").FirstAsync(ct);

        var category = new Category { Name = name, UserId = userId, Color = color, TypeId = expenseTypeId };
        db.Categories.Add(category);
        await db.SaveChangesAsync(ct);
        return category;
    }

    public async Task<Category> UpdateCategoryAsync(int id, Guid userId, string name, string color, CancellationToken ct)
    {
        var category = await db.Categories.FirstOrDefaultAsync(
            c => c.Id == id && c.UserId == userId && !c.IsSystem, ct)
            ?? throw new NotFoundException("category", id.ToString());
        category.Name = name;
        category.Color = color;
        await db.SaveChangesAsync(ct);
        return category;
    }

    public async Task<Category> UpdateSystemCategoryColorAsync(int id, string color, CancellationToken ct)
    {
        var category = await db.Categories.FirstOrDefaultAsync(c => c.Id == id && c.IsSystem, ct)
            ?? throw new NotFoundException("category", id.ToString());
        category.Color = color;
        await db.SaveChangesAsync(ct);
        return category;
    }

    public async Task DeleteCategoryAndReassignAsync(int id, Guid userId, int replacementId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE transaction SET category_id = {replacementId} WHERE category_id = {id}", ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE fixed_expense SET category_id = {replacementId} WHERE category_id = {id}", ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE category SET is_active = FALSE WHERE id = {id} AND user_id = {userId} AND is_system = FALSE", ct);
        await tx.CommitAsync(ct);
    }

    // ── Payment methods ──────────────────────────────────────────────────────

    public async Task<PaymentMethod> GetPaymentMethodAsync(Guid id, CancellationToken ct) =>
        await db.PaymentMethods.FirstOrDefaultAsync(m => m.Id == id, ct)
            ?? throw new NotFoundException("payment_method", id.ToString());

    public async Task<List<PaymentMethod>> ListPaymentMethodsAsync(Guid budgetProfileId, CancellationToken ct) =>
        await db.PaymentMethods
            .Where(m => m.IsActive && db.BudgetPeople.Any(p => p.Id == m.BudgetPersonId && p.BudgetProfileId == budgetProfileId))
            .OrderBy(m => m.Name)
            .ToListAsync(ct);

    public async Task<PaymentMethod> CreatePaymentMethodAsync(PaymentMethod method, CancellationToken ct)
    {
        db.PaymentMethods.Add(method);
        await db.SaveChangesAsync(ct);
        return method;
    }

    public async Task<PaymentMethod> UpdatePaymentMethodAsync(Guid id, string name, string color, string? alias, CancellationToken ct)
    {
        var method = await db.PaymentMethods.FirstOrDefaultAsync(m => m.Id == id, ct)
            ?? throw new NotFoundException("payment_method", id.ToString());
        method.Name = name;
        method.Color = color;
        method.Alias = alias;
        await db.SaveChangesAsync(ct);
        return method;
    }

    public async Task DeletePaymentMethodAndReassignAsync(Guid id, Guid replacementId, Guid budgetProfileId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE transaction SET payment_method_id = {replacementId}
            WHERE payment_method_id = {id}
              AND budget_period_id IN (SELECT bp.id FROM budget_period bp WHERE bp.budget_profile_id = {budgetProfileId})
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE savings_source SET payment_method_id = {replacementId}
            WHERE payment_method_id = {id} AND budget_profile_id = {budgetProfileId}
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE fixed_expense SET payment_method_id = {replacementId}
            WHERE payment_method_id = {id} AND budget_profile_id = {budgetProfileId}
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE payment_methods SET is_active = FALSE
            WHERE id = {id}
              AND budget_person_id IN (SELECT m.id FROM budget_to_profile_mapping m WHERE m.budget_profile_id = {budgetProfileId})
            """, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<PaymentMethod?> GetPaymentMethodByPlaidAccountIdAsync(string plaidAccountId, CancellationToken ct) =>
        await db.PaymentMethods.FirstOrDefaultAsync(m => m.PlaidAccountId == plaidAccountId && m.IsActive, ct);

    public async Task<PaymentMethod?> GetPaymentMethodByUserAndNameAsync(Guid userId, string name, CancellationToken ct) =>
        await db.PaymentMethods.FirstOrDefaultAsync(m => m.UserId == userId && m.Name == name && m.IsActive, ct);

    public async Task SetPaymentMethodBalanceAsync(Guid id, decimal owed, DateTimeOffset asOf, string source, CancellationToken ct)
    {
        // Tracked update, not ExecuteUpdate: a method read earlier in the same request must show the new balance.
        var method = await db.PaymentMethods.FirstOrDefaultAsync(m => m.Id == id, ct)
            ?? throw new NotFoundException("payment_method", id.ToString());
        method.BalanceOwed = owed;
        method.BalanceAsOf = asOf;
        method.BalanceSource = source;
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdatePaymentMethodPlaidAccountIdAsync(Guid id, string plaidAccountId, CancellationToken ct)
    {
        var method = await db.PaymentMethods.FirstOrDefaultAsync(m => m.Id == id, ct);
        if (method is null) return;
        method.PlaidAccountId = plaidAccountId;
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<PaymentMethod>> ListActivePaymentMethodsByPlaidItemIdAsync(Guid plaidItemId, CancellationToken ct) =>
        await db.PaymentMethods.Where(m => m.PlaidItemId == plaidItemId && m.IsActive).ToListAsync(ct);

    public async Task DeactivatePaymentMethodAsync(Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE fixed_expense SET payment_method_id = NULL WHERE payment_method_id = {id}", ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE savings_source SET payment_method_id = NULL WHERE payment_method_id = {id}", ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE payment_methods SET is_active = FALSE WHERE id = {id}", ct);
        await tx.CommitAsync(ct);
    }
}
