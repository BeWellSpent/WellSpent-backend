using WellSpent.Application.Common;
using WellSpent.Application.ExpenseSummary;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Reports;

public sealed record CardOwedDto(Guid PaymentMethodId, Money? Owed, string Status, Money? PaidToEarlierDebt = null);

/// <summary>
/// What is owed on each credit card at the end of each period. A bank-linked card walks backwards from the balance
/// the bank reported; a manual card walks forwards from the opening balance the user entered. Charges, refunds and
/// payments are the rows the totals already count (see <see cref="FlowTotals"/>); there is no second spend rule.
/// </summary>
public static class CardBalances
{
    public const string Ok = "ok", SetBalance = "setBalance", NoPayments = "noPayments";

    /// <summary>One card's net movement in one period: what was charged minus what was paid in (a payment into the card is a negative amount).</summary>
    public static decimal Movement(IEnumerable<Transaction> rows, Guid cardId, DateOnly? from = null)
    {
        decimal net = 0;
        foreach (var tx in rows)
        {
            if (tx.PaymentMethodId != cardId || tx.IsExcluded || SpendFilter.IsUnpaidFixed(tx)) continue;
            if (from is { } start && tx.Date is { } d && d < start) continue;
            var flow = tx.Flow ?? TransactionFlow.BySign(tx.Amount);
            if (TransactionFlow.CountsAsSpending(flow) || flow == TransactionFlow.Payment) net += tx.Amount;
        }
        return net;
    }

    /// <summary>What one card's payments in a period cleared of the debt owed when it started; payments go to the oldest debt first, so a payment beyond that debt settles the period's own charges.</summary>
    public static decimal PaidToEarlierDebt(IEnumerable<Transaction> rows, Guid cardId, decimal owedAtEnd, decimal movement, DateOnly? from = null)
    {
        var paid = 0m;
        foreach (var tx in rows)
        {
            if (tx.PaymentMethodId != cardId || tx.IsExcluded || SpendFilter.IsUnpaidFixed(tx)) continue;
            if (from is { } start && tx.Date is { } d && d < start) continue;
            if ((tx.Flow ?? TransactionFlow.BySign(tx.Amount)) == TransactionFlow.Payment) paid -= tx.Amount;
        }
        var owedAtStart = owedAtEnd - movement;
        return Math.Max(0m, Math.Min(paid, owedAtStart));
    }

    /// <summary>True when the card has at least one payment row, so a manual card's figure is not just a total that only grows.</summary>
    public static bool HasPayment(IEnumerable<Transaction> rows, Guid cardId) =>
        rows.Any(t => t.PaymentMethodId == cardId && !t.IsExcluded && (t.Flow ?? TransactionFlow.BySign(t.Amount)) == TransactionFlow.Payment);

    /// <param name="periodEnds">Each period's end date, oldest first.</param>
    /// <param name="movements">The card's net movement per period, in the same order (a manual card's already limited to rows from its opening date).</param>
    /// <returns>Owed at the end of each period, same order; null where the card has no figure yet.</returns>
    public static decimal?[] OwedByPeriod(PaymentMethod card, IReadOnlyList<DateOnly> periodEnds, IReadOnlyList<decimal> movements)
    {
        var owed = new decimal?[periodEnds.Count];
        if (card.BalanceOwed is not { } balance || card.BalanceAsOf is not { } asOf) return owed;
        var asOfDate = DateOnly.FromDateTime(asOf.UtcDateTime);

        if (card.BalanceSource == "plaid")
        {
            // Backwards: the bank's figure is true now, so each earlier end is that less what moved after it.
            var after = 0m;
            for (var i = periodEnds.Count - 1; i >= 0; i--)
            {
                owed[i] = balance - after;
                after += movements[i];
            }
        }
        else
        {
            // Forwards: the opening figure plus what moved since. A period that ended before it has no figure.
            var running = balance;
            for (var i = 0; i < periodEnds.Count; i++)
            {
                if (periodEnds[i] < asOfDate) continue;
                running += movements[i];
                owed[i] = running;
            }
        }
        return owed;
    }
}
