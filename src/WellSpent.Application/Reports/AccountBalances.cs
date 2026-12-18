using WellSpent.Application.ExpenseSummary;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Reports;

/// <summary>Cash, savings and card debt for a set of accounts at one period's end, plus what its card payments cleared.</summary>
public sealed record CashFigures(
    decimal? Checking, decimal? CheckingChange, decimal? Savings, decimal? CardsOwed, decimal? PaidToEarlierMonths, decimal? PaidBeforeTracking,
    decimal? CardsOwedThisPeriod = null);

/// <summary>
/// Real account balances on any day, worked from the balance the bank reported (or the user entered) through the
/// rows that moved the account: bank rows only for a bank-linked account, excluded ones included since the money
/// still moved; for a manual account, every counted row. Planned fixed rows never move a balance.
/// </summary>
public static class AccountBalances
{
    public const int CreditTypeId = 2, CheckingTypeId = 3, SavingsTypeId = 5;

    public static bool HasBalance(PaymentMethod pm) => pm.BalanceOwed is not null && pm.BalanceAsOf is not null;

    /// <summary>Cards, checking and savings carry a balance; cash, wallets and the rest do not.</summary>
    public static bool HoldsBalance(int? paymentTypeId) => paymentTypeId is CreditTypeId or CheckingTypeId or SavingsTypeId;

    public static bool Counts(PaymentMethod pm, Transaction tx) =>
        tx.PaymentMethodId == pm.Id && tx.Date is not null
        && (pm.BalanceSource == "plaid" ? tx.PlaidTransactionId is not null : !tx.IsExcluded && !SpendFilter.IsUnpaidFixed(tx));

    /// <summary>The balance at the end of <paramref name="day"/>: owed on a card, money in a checking or savings account.</summary>
    public static decimal At(PaymentMethod pm, IEnumerable<Transaction> rows, DateOnly day)
    {
        var asOf = DateOnly.FromDateTime(pm.BalanceAsOf!.Value.UtcDateTime);
        var sign = pm.PaymentTypeId == CreditTypeId ? 1m : -1m; // a charge raises what is owed and lowers cash
        var moved = 0m;
        foreach (var tx in rows)
        {
            if (!Counts(pm, tx)) continue;
            var date = tx.Date!.Value;
            if (date > asOf && date <= day) moved += tx.Amount;
            else if (date > day && date <= asOf) moved -= tx.Amount;
        }
        return pm.BalanceOwed!.Value + sign * moved;
    }

    /// <summary>What was paid into a card between two days, inclusive.</summary>
    public static decimal PaymentsIn(PaymentMethod card, IEnumerable<Transaction> rows, DateOnly start, DateOnly end) =>
        -rows.Where(t => Counts(card, t) && t.Date >= start && t.Date <= end && (t.Flow ?? TransactionFlow.BySign(t.Amount)) == TransactionFlow.Payment)
            .Sum(t => t.Amount);

    /// <summary>
    /// What one card's payments in period <paramref name="index"/> cleared of the debt owed when it started (oldest
    /// debt first), split into debt from before the budget's first period and the rest. Periods are every period of
    /// the budget, oldest first.
    /// </summary>
    public static (decimal Earlier, decimal BeforeTracking) PaidOff(
        PaymentMethod card, IReadOnlyList<Transaction> rows, IReadOnlyList<(DateOnly Start, DateOnly End)> periods, int index)
    {
        var untracked = Math.Max(0m, At(card, rows, periods[0].Start.AddDays(-1)));
        for (var i = 0; ; i++)
        {
            var owedAtStart = Math.Max(0m, At(card, rows, periods[i].Start.AddDays(-1)));
            var paidOld = Math.Min(Math.Max(0m, PaymentsIn(card, rows, periods[i].Start, periods[i].End)), owedAtStart);
            var fromUntracked = Math.Min(paidOld, untracked);
            untracked -= fromUntracked;
            if (i == index) return (paidOld - fromUntracked, fromUntracked);
        }
    }

    /// <summary>What is still owed on one card from the period's own charges: its balance less the debt from before the period that no payment has cleared yet (payments clear the oldest first).</summary>
    public static decimal OwedFromThisPeriod(
        PaymentMethod card, IReadOnlyList<Transaction> rows, IReadOnlyList<(DateOnly Start, DateOnly End)> periods, int index, DateOnly asAt)
    {
        var owedAtStart = Math.Max(0m, At(card, rows, periods[index].Start.AddDays(-1)));
        var paidOld = Math.Min(Math.Max(0m, PaymentsIn(card, rows, periods[index].Start, periods[index].End)), owedAtStart);
        return Math.Max(0m, At(card, rows, asAt) - (owedAtStart - paidOld));
    }

    /// <summary>The figures for <paramref name="accounts"/> in period <paramref name="index"/>, as of its end or <paramref name="today"/> if sooner.</summary>
    public static CashFigures For(
        IEnumerable<PaymentMethod> accounts, IReadOnlyDictionary<Guid, List<Transaction>> rowsByAccount,
        IReadOnlyList<(DateOnly Start, DateOnly End)> periods, int index, DateOnly today)
    {
        var withBalance = accounts.Where(HasBalance).ToList();
        var asAt = periods[index].End < today ? periods[index].End : today;
        var dayBefore = periods[index].Start.AddDays(-1);
        List<Transaction> Rows(PaymentMethod pm) => rowsByAccount.GetValueOrDefault(pm.Id) ?? [];

        var checking = withBalance.Where(a => a.PaymentTypeId == CheckingTypeId).ToList();
        var savings = withBalance.Where(a => a.PaymentTypeId == SavingsTypeId).ToList();
        var cards = withBalance.Where(a => a.PaymentTypeId == CreditTypeId).ToList();
        decimal? Sum(List<PaymentMethod> set, DateOnly day) => set.Count == 0 ? null : set.Sum(a => At(a, Rows(a), day));

        var checkingNow = Sum(checking, asAt);
        decimal? earlier = null, beforeTracking = null, thisPeriod = null;
        if (cards.Count > 0)
        {
            var paid = cards.Select(c => PaidOff(c, Rows(c), periods, index)).ToList();
            earlier = paid.Sum(p => p.Earlier);
            beforeTracking = paid.Sum(p => p.BeforeTracking);
            thisPeriod = cards.Sum(c => OwedFromThisPeriod(c, Rows(c), periods, index, asAt));
        }
        return new CashFigures(
            checkingNow, checkingNow - Sum(checking, dayBefore), Sum(savings, asAt), Sum(cards, asAt), earlier,
            beforeTracking is > 0 ? beforeTracking : null, thisPeriod);
    }

    /// <summary>Left after bills from real cash; null without a checking balance, so the caller keeps the budget rule. Cards count only what this period's own charges still owe, not older debt.</summary>
    public static decimal? LeftAfterBills(CashFigures cash, bool ended, decimal incomeStillExpected, decimal fixedToPay)
    {
        if (cash.Checking is not { } checking) return null;
        var owed = cash.CardsOwedThisPeriod ?? cash.CardsOwed ?? 0m;
        return ended ? checking - owed : checking + Math.Max(0m, incomeStillExpected) - fixedToPay - owed;
    }
}
