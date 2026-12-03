using WellSpent.Application.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Plaid;

/// <summary>
/// What an imported transaction is, from Plaid's classification (issue #119). Null means
/// ordinary spending or a refund, which the sign decides on save.
/// </summary>
public static class PlaidFlowMapping
{
    public static string? Resolve(string name, string? pfcPrimary, string? pfcDetailed)
    {
        // A payroll deposit Plaid didn't classify (no PFC data) is still income.
        if (name.Contains("payroll", StringComparison.OrdinalIgnoreCase)) return TransactionFlow.Income;
        if (pfcDetailed == "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT") return TransactionFlow.Payment;
        // Moves into savings are saving, not a transfer: they keep the Savings category and count.
        if (pfcDetailed is "TRANSFER_IN_SAVINGS" or "TRANSFER_OUT_SAVINGS") return null;
        return pfcPrimary switch
        {
            "INCOME" => TransactionFlow.Income,
            "TRANSFER_IN" or "TRANSFER_OUT" => TransactionFlow.Transfer,
            _ => null,
        };
    }

    /// <summary>
    /// Plaid filed the card-side leg of some card payments ("Payment Thank You-Mobile" on a Chase card) under a loan
    /// disbursement on older rows, and files the same payment as a credit-card payment on newer ones. Read an older row
    /// the way a new one arrives, or it would import as a refund and lower spending by the amount paid.
    /// </summary>
    public static (string Primary, string Detailed) NormalizeClassification(string name, decimal amount, string primary, string detailed) =>
        detailed == "LOAN_DISBURSEMENTS_OTHER_DISBURSEMENT" && amount < 0 && name.Contains("payment", StringComparison.OrdinalIgnoreCase)
            ? ("LOAN_PAYMENTS", "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT")
            : (primary, detailed);

    /// <summary>Money moving through the bank itself (paychecks, transfers, card payments): it only exists once posted, and the posted day is the one the bank statement shows. Card purchases keep the day they were made.</summary>
    public static bool IsBankMovement(string? flow) =>
        flow is TransactionFlow.Income or TransactionFlow.Transfer or TransactionFlow.Payment;

    /// <summary>Bank movements wait for the posted version and use its posted date; everything else is unchanged.</summary>
    public static PlaidImportedTransaction? ForImport(PlaidImportedTransaction tx, string? flow)
    {
        if (!IsBankMovement(flow)) return tx;
        if (tx.Pending) return null;
        return tx.PostedDate == default ? tx : tx with { Date = tx.PostedDate };
    }
}
