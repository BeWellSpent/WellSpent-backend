using MediatR;
using WellSpent.Application.Common;
using WellSpent.Application.ExpenseSummary;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Reports.GetCategoryTrends;

public sealed record GetCategoryTrendsQuery(Guid UserId, Guid BudgetProfileId, int Periods, long? BudgetPersonId) : IRequest<CategoryTrendsReportDto>;

/// <summary>
/// Spending per category across recent periods — the Expense Overview's own
/// figures, period by period — and the biggest movers: the current period
/// against the average of up to 3 before it.
/// </summary>
public sealed class GetCategoryTrendsQueryHandler(
    BudgetAccessGuard access, IBudgetProfileRepository profiles, ITransactionRepository transactions,
    IExpenseAllocationRepository allocations, IFixedExpenseRepository fixedExpenses, IUserRepository users)
    : IRequestHandler<GetCategoryTrendsQuery, CategoryTrendsReportDto>
{
    private const int MoverBaselinePeriods = 3;
    private const int MaxMovers = 5;

    private sealed record PeriodSpend(Dictionary<int, decimal> ByCategory, decimal Total, decimal PlannedIncome, decimal Left, FlowTotalsDto? Flows = null);

    public async Task<CategoryTrendsReportDto> Handle(GetCategoryTrendsQuery request, CancellationToken ct)
    {
        await access.EnsureMemberAsync(request.BudgetProfileId, request.UserId, ct);
        var isPro = ReportRules.IsPro(await users.GetByIdAsync(request.UserId, ct));
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var requested = Math.Clamp(request.Periods, 1, ReportRules.MaxPeriods);

        var loader = new ExpenseSummaryDataLoader(profiles, transactions, allocations, fixedExpenses);
        var inputs = await loader.LoadProfileAsync(request.BudgetProfileId, ct);
        // Movers always need the current period and up to 3 before it, even when fewer are shown.
        var periods = ReportRules.RecentStarted(await profiles.ListPeriodsAsync(request.BudgetProfileId, ct) ?? [], today, Math.Max(requested, MoverBaselinePeriods + 1));

        var spend = new List<PeriodSpend?>();
        var rowsByPeriod = new List<List<Transaction>?>();
        for (var i = 0; i < periods.Count; i++)
        {
            if (ReportRules.IsLocked(isPro, periods.Count - 1 - i))
            {
                spend.Add(null);
                rowsByPeriod.Add(null);
                continue;
            }
            var data = await loader.LoadPeriodAsync(periods[i], inputs, ct);
            var summary = new ExpenseSummaryCalculator(data).Response();
            rowsByPeriod.Add(Mine(data.AllTransactions, inputs, request.BudgetPersonId).ToList());
            spend.Add(Spend(summary, request.BudgetPersonId) with { Flows = FlowTotals.Compute(Mine(data.AllTransactions, inputs, request.BudgetPersonId), CreditMethods(inputs, request.BudgetPersonId)) });
        }

        var shown = periods.Count - Math.Min(requested, periods.Count);
        var cardsByPeriod = CardsAt(periods, rowsByPeriod, inputs, request.BudgetPersonId);
        // Running total over the periods shown, oldest first; a locked period adds nothing.
        var running = 0m;
        var periodDtos = periods.Select((p, i) =>
            {
                if (spend[i] is not { } s)
                    return new TrendPeriodDto(p.Id, p.StartDate, p.EndDate, true, null, null, [], InProgress: p.EndDate >= today);
                if (i >= shown) running += s.Left;
                return new TrendPeriodDto(p.Id, p.StartDate, p.EndDate, false, Money.FromDecimal(s.Total), ReportRules.Percent(s.Total, s.PlannedIncome),
                    s.ByCategory.Where(c => c.Value != 0).OrderByDescending(c => c.Value)
                        .Select(c => new CategoryAmountDto(c.Key, Money.FromDecimal(c.Value), ReportRules.Percent(c.Value, s.PlannedIncome))).ToList(), s.Flows,
                    InProgress: p.EndDate >= today, LeftAfterBills: Money.FromDecimal(s.Left), LeftRunningTotal: Money.FromDecimal(running),
                    CardsOwed: cardsByPeriod[i].Owed, Cards: cardsByPeriod[i].Cards,
                    PaidToEarlierDebt: cardsByPeriod[i].PaidOff, CashAfterCardPayments: cardsByPeriod[i].PaidOff is { } paidOff ? Money.FromDecimal(s.Left - paidOff.ToDecimal()) : null);
            })
            .Skip(shown)
            .ToList();

        // A period that has only just begun always looks empty beside full ones, so movers describe the latest finished period.
        var currentIndex = periods.FindLastIndex(p => p.EndDate < today);
        var movers = currentIndex < 0 ? [] : Movers(spend.Take(currentIndex + 1).ToList());
        return new CategoryTrendsReportDto(periodDtos, movers, movers.Count > 0 ? periods[currentIndex].Id : null);
    }

    /// <summary>Owed on each credit card in scope at the end of every period (see <see cref="CardBalances"/>); empty for a locked period.</summary>
    private static List<(Money? Owed, Money? PaidOff, List<CardOwedDto> Cards)> CardsAt(
        List<BudgetPeriod> periods, List<List<Transaction>?> rows, ExpenseSummaryProfileInputs inputs, long? personId)
    {
        var result = periods.Select(_ => (Owed: (Money?)null, PaidOff: (Money?)null, Cards: new List<CardOwedDto>())).ToList();
        var ends = periods.Select(p => p.EndDate).ToList();
        var allRows = rows.Where(r => r is not null).SelectMany(r => r!).ToList();
        var creditIds = CreditMethods(inputs, personId);
        foreach (var card in inputs.PaymentMethods.Where(pm => creditIds.Contains(pm.Id)))
        {
            var hasBalance = card.BalanceOwed is not null && card.BalanceAsOf is not null;
            if (!hasBalance || (card.BalanceSource == "manual" && !CardBalances.HasPayment(allRows, card.Id)))
            {
                var status = hasBalance ? CardBalances.NoPayments : CardBalances.SetBalance;
                for (var i = 0; i < periods.Count; i++)
                    if (rows[i] is not null) result[i].Cards.Add(new CardOwedDto(card.Id, null, status));
                continue;
            }

            var from = card.BalanceSource == "manual" ? DateOnly.FromDateTime(card.BalanceAsOf!.Value.UtcDateTime) : (DateOnly?)null;
            var movements = rows.Select(r => r is null ? 0m : CardBalances.Movement(r, card.Id, from)).ToList();
            var owed = CardBalances.OwedByPeriod(card, ends, movements);
            // A manual card's forward walk cannot cross a locked period, whose movement is unknown.
            var blocked = false;
            for (var i = 0; i < periods.Count; i++)
            {
                if (rows[i] is null && card.BalanceSource == "manual" && ends[i] >= from) blocked = true;
                if (rows[i] is null || blocked || owed[i] is not { } figure) continue;
                var paidOff = CardBalances.PaidToEarlierDebt(rows[i]!, card.Id, figure, movements[i], from);
                result[i].Cards.Add(new CardOwedDto(card.Id, Money.FromDecimal(figure), CardBalances.Ok, Money.FromDecimal(paidOff)));
            }
        }

        for (var i = 0; i < result.Count; i++)
        {
            var figures = result[i].Cards.Where(c => c.Owed is not null).Select(c => c.Owed!.Value.ToDecimal()).ToList();
            var paidOff = result[i].Cards.Where(c => c.PaidToEarlierDebt is not null).Sum(c => c.PaidToEarlierDebt!.Value.ToDecimal());
            result[i] = (figures.Count > 0 ? Money.FromDecimal(figures.Sum()) : null, figures.Count > 0 ? Money.FromDecimal(paidOff) : null, result[i].Cards);
        }
        return result;
    }

    /// <summary>The credit cards in scope: one person's, or everyone's.</summary>
    private static HashSet<Guid> CreditMethods(ExpenseSummaryProfileInputs inputs, long? personId) =>
        inputs.PaymentMethods.Where(pm => pm.PaymentTypeId == FlowTotals.CreditPaymentTypeId && (personId is null || pm.BudgetPersonId == personId))
            .Select(pm => pm.Id).ToHashSet();

    /// <summary>One person's transactions by payment-method attribution, as the totals use; everyone's otherwise.</summary>
    private static IEnumerable<Transaction> Mine(List<Transaction> all, ExpenseSummaryProfileInputs inputs, long? personId)
    {
        if (personId is not { } person) return all;
        var methods = inputs.PaymentMethods.Where(pm => pm.BudgetPersonId == person).Select(pm => pm.Id).ToHashSet();
        return all.Where(t => t.PaymentMethodId is { } id && methods.Contains(id));
    }

    /// <summary>Everyone: the Overview rows plus uncategorized as category 0. One person: their own breakdowns.</summary>
    private static PeriodSpend Spend(GetExpenseSummaryDto summary, long? personId)
    {
        if (personId is { } person)
        {
            var mine = summary.People.FirstOrDefault(p => p.BudgetPersonId == person);
            var byCategory = summary.OverviewCategories.ToDictionary(
                c => c.CategoryId,
                c => c.PersonBreakdowns.FirstOrDefault(b => b.BudgetPersonId == person)?.ActualTotal.ToDecimal() ?? 0m);
            return new PeriodSpend(byCategory, mine?.SpentActual.ToDecimal() ?? 0m, mine?.IncomePlanned.ToDecimal() ?? 0m, mine?.LeftAfterBills.ToDecimal() ?? 0m);
        }

        var all = summary.OverviewCategories.ToDictionary(c => c.CategoryId, c => c.ActualTotal?.ToDecimal() ?? 0m);
        var uncategorized = summary.UncategorizedActual.ToDecimal();
        if (uncategorized != 0) all[0] = uncategorized;
        return new PeriodSpend(all, summary.TotalActualIncludingSavings.ToDecimal(), summary.IncomeFromSources.ToDecimal(), summary.People.Sum(p => p.LeftAfterBills.ToDecimal()));
    }

    private static List<CategoryMoverDto> Movers(List<PeriodSpend?> spend)
    {
        if (spend.Count < 2 || spend[^1] is not { } current) return [];
        var baseline = spend.Take(spend.Count - 1).TakeLast(MoverBaselinePeriods).OfType<PeriodSpend>().ToList();
        if (baseline.Count == 0) return [];

        return current.ByCategory.Keys.Concat(baseline.SelectMany(b => b.ByCategory.Keys)).Distinct()
            .Select(id =>
            {
                var now = current.ByCategory.GetValueOrDefault(id);
                var average = baseline.Average(b => b.ByCategory.GetValueOrDefault(id));
                return (Id: id, Now: now, Average: average, Delta: now - average);
            })
            .Where(m => Math.Abs(m.Delta) >= 1)
            .OrderByDescending(m => Math.Abs(m.Delta))
            .Take(MaxMovers)
            .Select(m => new CategoryMoverDto(m.Id, Money.FromDecimal(m.Now), Money.FromDecimal(Math.Round(m.Average, 2)),
                Money.FromDecimal(Math.Round(m.Delta, 2)), ReportRules.Percent(m.Delta, current.PlannedIncome)))
            .ToList();
    }
}
