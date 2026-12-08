using WellSpent.Application.Common;
using WellSpent.Application.ExpenseSummary;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Reports;

public sealed record CardOwedDto(Guid PaymentMethodId, Money? Owed, string Status);

/// <summary>What is owed on each credit card at a period's end; the balance itself comes from <see cref="AccountBalances"/>.</summary>
public static class CardBalances
{
    public const string Ok = "ok", SetBalance = "setBalance", NoPayments = "noPayments";

    /// <summary>True when the card has at least one payment row, so a manual card's figure is not just a total that only grows.</summary>
    public static bool HasPayment(IEnumerable<Transaction> rows, Guid cardId) =>
        rows.Any(t => t.PaymentMethodId == cardId && !t.IsExcluded && (t.Flow ?? TransactionFlow.BySign(t.Amount)) == TransactionFlow.Payment);

    /// <summary>One card's line at a period's end: its owed figure, or why there is none.</summary>
    public static CardOwedDto At(PaymentMethod card, List<Transaction> rows, DateOnly day)
    {
        if (!AccountBalances.HasBalance(card)) return new CardOwedDto(card.Id, null, SetBalance);
        if (card.BalanceSource == "manual" && !HasPayment(rows, card.Id)) return new CardOwedDto(card.Id, null, NoPayments);
        return new CardOwedDto(card.Id, Money.FromDecimal(AccountBalances.At(card, rows, day)), Ok);
    }
}
