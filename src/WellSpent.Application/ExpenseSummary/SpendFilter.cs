using WellSpent.Domain.Entities;

namespace WellSpent.Application.ExpenseSummary;

/// <summary>
/// What counts as spend, in one place. Mirrors Go's spend_filter.go — shared
/// by the Expense Summary (computes the balance the user is shown) and, once
/// ported, period carryover (turns that balance into next period's
/// transactions). They must agree.
/// </summary>
public static class SpendFilter
{
    private const int FixedTransactionTypeId = 1;

    /// <summary>
    /// Explicitly excluded by the user, or a flow that is never spending: income (a
    /// payroll deposit is not a purchase) and payment (a card payment settles a balance
    /// already counted when it was spent; counting it too cancelled the card's purchases).
    /// Transfers count, signed: a Zelle to the landlord is rent.
    /// </summary>
    public static bool IsNonSpendTransaction(Transaction tx) =>
        tx.IsExcluded || !TransactionFlow.CountsAsSpending(tx.Flow) || IsOwnAccountTransferIn(tx);

    /// <summary>
    /// Money moved in from one of the person's own accounts (savings to checking): it funds spending,
    /// it doesn't refund any. Counting it signed made a category read negative whenever its payments
    /// were funded that way. Only Plaid's own-account classification qualifies — a Zelle from a
    /// friend is a reimbursement and still lowers the spend it repays.
    /// </summary>
    public static bool IsOwnAccountTransferIn(Transaction tx) =>
        tx.Flow == TransactionFlow.Transfer && tx.Amount < 0 && tx.PlaidPfcDetailed == OwnAccountTransferIn;

    private const string OwnAccountTransferIn = "TRANSFER_IN_ACCOUNT_TRANSFER";

    /// <summary>A Fixed obligation that hasn't been marked paid: planned, not spent.</summary>
    public static bool IsUnpaidFixed(Transaction tx) => IsFixed(tx) && !tx.IsPaid;

    public static bool IsFixed(Transaction tx) => tx.TransactionTypeId == FixedTransactionTypeId;
}
