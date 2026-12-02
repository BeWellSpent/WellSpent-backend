using WellSpent.Domain.Entities;

namespace WellSpent.Domain.Abstractions;

/// <summary>Mirrors Go's separate FixedExpenseRepository (not folded into ITransactionRepository, matching that same split in Go).</summary>
public interface IFixedExpenseRepository
{
    Task<FixedExpense> CreateAsync(FixedExpense fixedExpense, CancellationToken ct);
    Task<FixedExpense> GetByIdAsync(Guid id, CancellationToken ct);

    /// <summary>focusedPersonId, when set, restricts to templates attributed (via payment method) to that person plus unattributed ones — same rule as ITransactionRepository.ListTransactionsAsync. Defaults to unfiltered for every other caller (rollover, Plaid sync, manual-match, expense summary).</summary>
    Task<List<FixedExpense>> ListAsync(Guid budgetProfileId, CancellationToken ct, int? focusedPersonId = null);

    /// <summary>Full replace, scoped by (id, budgetProfileId).</summary>
    Task<FixedExpense> UpdateAsync(FixedExpense fixedExpense, CancellationToken ct);

    /// <summary>Brings the template up to what actually happened when a bill was paid: amount and due date only.</summary>
    Task UpdateFromPaymentAsync(
        Guid id, decimal plannedAmount, int dayOfMonth, int dayOfWeek, DateOnly? anchorDate, CancellationToken ct);

    Task DeactivateAsync(Guid id, Guid budgetProfileId, CancellationToken ct);

    /// <summary>Deactivates and stamps PaidOffDate in one update — the moment a payment brings the amount-based remaining balance to zero. Never touches EndDate.</summary>
    Task SetPaidOffAsync(Guid id, Guid budgetProfileId, DateOnly paidOffDate, CancellationToken ct);

    /// <summary>Sum of Amount across every paid transaction linked to this template, across all periods — the amount-based basis for FixedExpensePayoff.RemainingBalance. Zero when there are none.</summary>
    Task<decimal> SumPaidAmountAsync(Guid fixedExpenseId, CancellationToken ct);

    Task<bool> HasTransactionOnDateAsync(Guid fixedExpenseId, DateOnly targetDate, CancellationToken ct);

    /// <summary>
    /// This fixed expense's transaction in any live period, preferring an
    /// unpaid one — null when none exists. Used by UpdateFixedExpense to ask
    /// "does the bill exist at all", not "is it unpaid" (issue #62: asking the
    /// narrower question made an already-paid bill look absent and spawned a
    /// duplicate).
    /// </summary>
    Task<Transaction?> GetTransactionAsync(Guid fixedExpenseId, Guid budgetProfileId, CancellationToken ct);

    /// <summary>Deletes this bill's unpaid rows in the open period only; earlier periods are never touched.</summary>
    Task DeleteUnpaidTransactionsAsync(Guid fixedExpenseId, Guid budgetProfileId, CancellationToken ct);

    /// <summary>The ids <see cref="DeleteUnpaidTransactionsAsync"/> would delete, so a caller can release what depends on them first.</summary>
    Task<List<Guid>> ListUnpaidTransactionIdsAsync(Guid fixedExpenseId, Guid budgetProfileId, CancellationToken ct);

    /// <summary>Propagates a template edit onto the current period's unpaid transaction.</summary>
    Task UpdateTransactionFromFixedExpenseAsync(
        Guid fixedExpenseId, Guid budgetProfileId, string name, decimal plannedAmount,
        int? categoryId, Guid? paymentMethodId, DateOnly date, CancellationToken ct, string? flow = null);

    /// <summary>Propagates a template edit onto an already-paid transaction — name/category/payment method only, never the amount or paid state.</summary>
    Task UpdatePaidTransactionFromFixedExpenseAsync(
        Guid fixedExpenseId, Guid budgetProfileId, string name, int? categoryId, Guid? paymentMethodId, CancellationToken ct, string? flow = null);

    /// <summary>This fixed expense's unpaid transaction in a period, closest to targetDate — period-scoped and unpaid-only, unlike GetTransactionAsync.</summary>
    Task<Transaction?> GetUnpaidTransactionInPeriodAsync(Guid fixedExpenseId, Guid budgetPeriodId, DateOnly? targetDate, CancellationToken ct);

    /// <summary>Same as GetUnpaidTransactionInPeriodAsync but regardless of paid status — the fallback when the bill was already paid by hand before its Plaid import arrived (issue #90).</summary>
    Task<Transaction?> GetTransactionInPeriodAsync(Guid fixedExpenseId, Guid budgetPeriodId, DateOnly? targetDate, CancellationToken ct);
}
