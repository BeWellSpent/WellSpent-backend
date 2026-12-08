using System.Diagnostics;
using MediatR;
using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Application.ExpenseSummary;
using WellSpent.Application.Reports;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.ExpenseSummary.GetExpenseSummary;

/// <param name="IncludeCash">Adds each person's real cash figures and recomputes left after bills from them; only Home asks.</param>
public sealed record GetExpenseSummaryQuery(Guid UserId, Guid BudgetPeriodId, bool FocusedView, bool IncludeCash = false) : IRequest<GetExpenseSummaryDto>;

/// <summary>
/// Mirrors Go's ExpenseSummaryService.GetSummary: resolve the period, check
/// membership, load every input fresh (no caching/storage), optionally scope
/// it to the caller's own person via ApplyFocusedView, then hand it to the
/// pure ExpenseSummaryCalculator.
/// </summary>
public sealed class GetExpenseSummaryQueryHandler(
    BudgetAccessGuard access, IBudgetProfileRepository profiles, ITransactionRepository transactions,
    IExpenseAllocationRepository allocations, IFixedExpenseRepository fixedExpenses, ILogger<GetExpenseSummaryQueryHandler> logger)
    : IRequestHandler<GetExpenseSummaryQuery, GetExpenseSummaryDto>
{
    public async Task<GetExpenseSummaryDto> Handle(GetExpenseSummaryQuery request, CancellationToken ct)
    {
        var period = await profiles.GetPeriodByIdAsync(request.BudgetPeriodId, ct);
        await access.EnsureMemberAsync(period.BudgetProfileId, request.UserId, ct);

        var loader = new ExpenseSummaryDataLoader(profiles, transactions, allocations, fixedExpenses);
        var inputs = await loader.LoadProfileAsync(period.BudgetProfileId, ct);
        var data = await loader.LoadPeriodAsync(period, inputs, ct);

        var myPersonId = data.People.FirstOrDefault(p => p.UserId == request.UserId)?.Id;
        if (request.FocusedView && myPersonId is { } mine) ApplyFocusedView(data, mine);

        var response = new ExpenseSummaryCalculator(data).Response();
        return request.IncludeCash ? await WithCashAsync(response, data, inputs, ct) : response;
    }

    /// <summary>Each person's checking, savings and card debt from real balances, what their card payments cleared, and left after bills from that cash.</summary>
    private async Task<GetExpenseSummaryDto> WithCashAsync(GetExpenseSummaryDto response, ExpenseSummaryData data, ExpenseSummaryProfileInputs inputs, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var period = data.Period;
        var allPeriods = ((await profiles.ListPeriodsAsync(period.BudgetProfileId, ct)) ?? []).OrderBy(p => p.StartDate).ToList();
        var index = allPeriods.FindIndex(p => p.Id == period.Id);
        var accounts = inputs.PaymentMethods.Where(AccountBalances.HasBalance).ToList();
        if (index < 0 || accounts.Count == 0) return response;

        var since = accounts.Select(a => DateOnly.FromDateTime(a.BalanceAsOf!.Value.UtcDateTime)).Append(allPeriods[0].StartDate).Min();
        var rowsByAccount = ((await transactions.ListBalanceRowsAsync(accounts.Select(a => a.Id).ToList(), since, ct)) ?? [])
            .GroupBy(r => r.PaymentMethodId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        var spans = allPeriods.Select(p => (p.StartDate, p.EndDate)).ToList();
        var ended = period.EndConfirmed && period.EndDate < data.Now;

        var people = response.People.Select(p =>
        {
            var cash = AccountBalances.For(accounts.Where(a => a.BudgetPersonId == p.BudgetPersonId), rowsByAccount, spans, index, data.Now);
            var left = AccountBalances.LeftAfterBills(cash, ended, p.IncomePlanned.ToDecimal() - p.IncomeActual.ToDecimal(), p.FixedToPay.ToDecimal());
            return p with
            {
                LeftAfterBills = left is { } l ? Money.FromDecimal(l) : p.LeftAfterBills,
                CheckingBalance = M(cash.Checking), CheckingChange = M(cash.CheckingChange), SavingsBalance = M(cash.Savings),
                CardsOwed = M(cash.CardsOwed), PaidToEarlierMonths = M(cash.PaidToEarlierMonths), PaidBeforeTracking = M(cash.PaidBeforeTracking),
            };
        }).ToList();

        logger.LogInformation(
            "expense_summary.cash budget_id={BudgetId} period_id={PeriodId} accounts={Accounts} rows={Rows} people={People} elapsed_ms={Elapsed}",
            period.BudgetProfileId, period.Id, accounts.Count, rowsByAccount.Values.Sum(r => r.Count), people.Count, clock.ElapsedMilliseconds);
        return response with { People = people };
    }

    private static Money? M(decimal? value) => value is { } v ? Money.FromDecimal(v) : null;

    /// <summary>Restricts data in place to rows attributed to myPersonId plus unattributed ones, before the calculator ever sees it — every total downstream is scoped for free.</summary>
    internal static void ApplyFocusedView(ExpenseSummaryData data, int myPersonId)
    {
        var pmPersonMap = data.PaymentMethods
            .Where(pm => pm.BudgetPersonId is not null)
            .ToDictionary(pm => pm.Id, pm => pm.BudgetPersonId!.Value);

        bool Mine(int? personId) => personId is null || personId == myPersonId;
        bool MineViaMethod(Guid? methodId) =>
            methodId is null || !pmPersonMap.TryGetValue(methodId.Value, out var personId) || personId == myPersonId;

        data.Transactions = data.Transactions.Where(t => MineViaMethod(t.PaymentMethodId)).ToList();
        data.IncomeTransactions = data.IncomeTransactions.Where(t => MineViaMethod(t.PaymentMethodId)).ToList();
        data.Allocations = data.Allocations.Where(a => Mine(a.BudgetPersonId)).ToList();
        data.SavingsSources = data.SavingsSources.Where(s => Mine(s.BudgetPersonId)).ToList();
        data.ActiveFixedExpenses = data.ActiveFixedExpenses.Where(fe => MineViaMethod(fe.PaymentMethodId)).ToList();
        data.IncomeSources = data.IncomeSources.Where(s => Mine(s.BudgetPersonId)).ToList();
        data.IncomeEntries = data.IncomeEntries.Where(e => Mine(e.BudgetPersonId)).ToList();
        // Person cards: only the caller's own, never other members showing zeros.
        data.People = data.People.Where(p => p.Id == myPersonId).ToList();
    }
}
