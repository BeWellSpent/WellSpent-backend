using WellSpent.Application.Common;
using WellSpent.Application.ExpenseSummary;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Reports;

public sealed record FlowTotalsDto(
    Money MoneyIn, Money MoneyOut, Money Income, Money Refunds, Money TransfersIn, Money Spent, Money TransfersOut, Money PaidToCards, Money? OwnTransfers = null,
    Money? CardsCharged = null, Money? CardsOwedChange = null);

/// <summary>A period's money by flow, as positive magnitudes (the Reports "money in · out · moved" card).</summary>
public static class FlowTotals
{
    /// <summary>
    /// Skips excluded rows and unpaid fixed bills, like every total. A card payment shows on both
    /// accounts when both are linked, so it counts once: the larger of its outgoing and incoming legs.
    /// </summary>
    /// <summary>The payment_type lookup id of Credit (seeded in migration 000001; mirrors PaymentType.CREDIT).</summary>
    public const int CreditPaymentTypeId = 2;

    /// <param name="creditMethodIds">The credit-card payment methods in this scope. When present, the totals also carry what was charged on them and how much the amount owed moved (charged minus paid); null or empty leaves those two off, since no card means nothing to compare.</param>
    public static FlowTotalsDto Compute(IEnumerable<Transaction> transactions, IReadOnlySet<Guid>? creditMethodIds = null)
    {
        decimal income = 0, refunds = 0, transfersIn = 0, spent = 0, transfersOut = 0, paymentsOut = 0, paymentsIn = 0, movedOut = 0, movedIn = 0, charged = 0;
        foreach (var tx in transactions)
        {
            if (tx.IsExcluded || SpendFilter.IsUnpaidFixed(tx)) continue;
            var amount = tx.Amount;
            var flow = tx.Flow ?? TransactionFlow.BySign(amount);
            // Charged on a card is the spending the totals count (refunds lower it), the same rows Spent counts.
            if (creditMethodIds is { Count: > 0 } && tx.PaymentMethodId is { } cardId && creditMethodIds.Contains(cardId) && TransactionFlow.CountsAsSpending(flow))
                charged += amount;
            switch (flow)
            {
                case TransactionFlow.Income: income -= amount; break;
                case TransactionFlow.Refund: refunds -= amount; break;
                case TransactionFlow.Spend: spent += amount; break;
                case TransactionFlow.Transfer when amount < 0: transfersIn -= amount; break;
                case TransactionFlow.Transfer: transfersOut += amount; break;
                case TransactionFlow.Payment when amount < 0: paymentsIn -= amount; break;
                case TransactionFlow.Payment: paymentsOut += amount; break;
                case TransactionFlow.OwnTransfer when amount < 0: movedIn -= amount; break;
                case TransactionFlow.OwnTransfer: movedOut += amount; break;
            }
        }
        static decimal P(decimal v) => Math.Max(0, v);
        static Money M(decimal v) => Money.FromDecimal(v);
        // Card payments stay out of moneyOut: the purchases they settle already counted. So do moves between
        // the person's own accounts, counted once (the larger of their legs, since both may be linked).
        var paidToCards = P(Math.Max(paymentsOut, paymentsIn));
        var hasCards = creditMethodIds is { Count: > 0 };
        return new FlowTotalsDto(
            M(P(income) + P(refunds) + P(transfersIn)), M(P(spent) + P(transfersOut)),
            M(P(income)), M(P(refunds)), M(P(transfersIn)), M(P(spent)), M(P(transfersOut)), M(paidToCards),
            M(P(Math.Max(movedOut, movedIn))),
            hasCards ? M(charged) : null, hasCards ? M(charged - paidToCards) : null);
    }
}
