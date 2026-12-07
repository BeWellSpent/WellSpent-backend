using System.Diagnostics;
using MediatR;
using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Application.ExpenseSummary;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.ExpenseSummary.GetExpenseSummary;

public sealed record GetExpenseSummaryQuery(Guid UserId, Guid BudgetPeriodId, bool FocusedView, bool IncludeBroughtIn = false) : IRequest<GetExpenseSummaryDto>;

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
        return request.IncludeBroughtIn
            ? await WithBroughtInAsync(response, period, loader, inputs, request.FocusedView ? myPersonId : null, ct)
            : response;
    }

    /// <summary>Adds each person's broughtIn: their left after bills over every earlier period, from the first one they took part in.</summary>
    private async Task<GetExpenseSummaryDto> WithBroughtInAsync(
        GetExpenseSummaryDto response, BudgetPeriod period, ExpenseSummaryDataLoader loader, ExpenseSummaryProfileInputs inputs,
        int? focusedPersonId, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var earlier = ((await profiles.ListPeriodsAsync(period.BudgetProfileId, ct)) ?? [])
            .Where(p => p.StartDate < period.StartDate).OrderBy(p => p.StartDate).ToList();
        var byPerson = response.People.ToDictionary(p => p.BudgetPersonId, _ => new List<EarlierPersonPeriod>());

        foreach (var earlierPeriod in earlier)
        {
            var data = await loader.LoadPeriodAsync(earlierPeriod, inputs, ct);
            if (focusedPersonId is { } mine) ApplyFocusedView(data, mine);
            var lefts = new ExpenseSummaryCalculator(data).Response().People.ToDictionary(p => p.BudgetPersonId, p => p.LeftAfterBills.ToDecimal());
            foreach (var person in data.People.Where(p => byPerson.ContainsKey(p.Id)))
            {
                byPerson[person.Id].Add(new EarlierPersonPeriod(lefts.GetValueOrDefault(person.Id), BroughtInCalculator.TookPart(data, person)));
            }
        }

        logger.LogInformation(
            "expense_summary.brought_in budget_id={BudgetId} period_id={PeriodId} earlier_periods={Earlier} people={People} elapsed_ms={Elapsed}",
            period.BudgetProfileId, period.Id, earlier.Count, byPerson.Count, clock.ElapsedMilliseconds);

        return response with
        {
            People = response.People.Select(p => p with
            {
                BroughtIn = BroughtInCalculator.Compute(byPerson[p.BudgetPersonId]) is { } value ? Money.FromDecimal(value) : null,
            }).ToList(),
        };
    }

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
