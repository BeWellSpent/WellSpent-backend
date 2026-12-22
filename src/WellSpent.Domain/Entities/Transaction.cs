namespace WellSpent.Domain.Entities;

/// <summary>A spend, saving, or fixed expense within a period.</summary>
public sealed class Transaction
{
    public Guid Id { get; set; }
    public string? Name { get; set; }
    public decimal Amount { get; set; }
    public decimal PlannedAmount { get; set; }
    public DateOnly? Date { get; set; }
    public DateOnly? RenewalDate { get; set; }
    public Guid? BudgetPeriodId { get; set; }
    public int? CategoryId { get; set; }
    public Guid? PaymentMethodId { get; set; }
    public int? TransactionFrequencyId { get; set; }

    /// <summary>1 = Fixed, 2 = Variable.</summary>
    public int? TransactionTypeId { get; set; }

    public bool IsPaid { get; set; }
    public DateOnly? PaidDate { get; set; }

    /// <summary>Set when spawned from a FixedExpense template.</summary>
    public Guid? FixedExpenseId { get; set; }

    /// <summary>Backend-internal dedup key for a Plaid-imported row; never exposed on the wire — IsPlaidImported is derived from whether this is set.</summary>
    public string? PlaidTransactionId { get; set; }

    /// <summary>The bank link that delivered this row; null when unknown (imported before the column existed). Never exposed on the wire.</summary>
    public Guid? PlaidItemId { get; set; }

    public bool IsExcluded { get; set; }

    /// <summary>A <see cref="TransactionFlow"/> value. Null only before save: the database derives it then (from the sign) unless set explicitly.</summary>
    public string? Flow { get; set; }

    /// <summary>Set when this transaction was converted into an installment plan. Also IsExcluded.</summary>
    public Guid? InstallmentFixedExpenseId { get; set; }

    public string? PlaidPfcPrimary { get; set; }
    public string? PlaidPfcDetailed { get; set; }
    public string? PlaidReferenceNumber { get; set; }
    public string? PlaidPpdId { get; set; }

    /// <summary>True on exactly the one payment that brought its linked FixedExpense's remaining balance to zero, strictly before EndDate.</summary>
    public bool FixedExpensePaidOffEarly { get; set; }

    /// <summary>Set by a manual override of period assignment; any reassignment/backfill logic must never touch a row where this is true.</summary>
    public bool PeriodOverridden { get; set; }
}
