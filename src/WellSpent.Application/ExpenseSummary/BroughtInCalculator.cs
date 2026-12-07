using WellSpent.Domain.Entities;

namespace WellSpent.Application.ExpenseSummary;

/// <summary>One person's earlier period: their left after bills, and whether they took part in it at all.</summary>
public readonly record struct EarlierPersonPeriod(decimal Left, bool Active);

/// <summary>
/// What a person brings into the viewed period (#143): the sum of their left after bills over every earlier
/// period, counted from the first one they took part in. A person added to the budget later is not credited
/// their planned income for months before they joined.
/// </summary>
public static class BroughtInCalculator
{
    /// <summary>Null when they took part in no earlier period, so there is nothing to bring in.</summary>
    public static decimal? Compute(IReadOnlyList<EarlierPersonPeriod> earlierOldestFirst)
    {
        var first = -1;
        for (var i = 0; i < earlierOldestFirst.Count; i++)
        {
            if (!earlierOldestFirst[i].Active) continue;
            first = i;
            break;
        }
        return first < 0 ? null : earlierOldestFirst.Skip(first).Sum(p => p.Left);
    }

    /// <summary>Took part: any transaction on one of their payment methods (any flow, excluded or not), or an income entry.</summary>
    public static bool TookPart(ExpenseSummaryData data, BudgetPerson person)
    {
        if (data.IncomeEntries.Any(e => e.BudgetPersonId == person.Id)) return true;
        var methods = data.PaymentMethods.Where(pm => pm.BudgetPersonId == person.Id).Select(pm => pm.Id).ToHashSet();
        return methods.Count > 0 && data.AllTransactions.Any(t => t.PaymentMethodId is { } id && methods.Contains(id));
    }
}
