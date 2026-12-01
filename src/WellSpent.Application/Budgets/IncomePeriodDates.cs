using WellSpent.Application.FixedExpenses;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Budgets;

/// <summary>
/// Pure period-boundary calculator driven by a household's actual income schedule
/// instead of the calendar. No I/O, no clock dependency beyond the parameters the
/// caller supplies. Falls back to <see cref="BudgetPeriodDates"/>'s calendar math
/// when no income source has a regular, currently-effective schedule.
/// </summary>
public static class IncomePeriodDates
{
    /// <summary>Has a schedule to compute from — not one-off, and an anchor is set.</summary>
    public static bool IsRegular(IncomeSource source) => source.PaymentFrequency != "one_off" && source.AnchorDate is not null;

    /// <summary>Whether this schedule version is the one in force on `asOf` (EffectiveFrom inclusive, EffectiveTo exclusive).</summary>
    public static bool IsEffectiveAt(IncomeSource source, DateOnly asOf) =>
        (source.EffectiveFrom is null || source.EffectiveFrom <= asOf) &&
        (source.EffectiveTo is null || asOf < source.EffectiveTo);

    /// <summary>The next date on or after `onOrAfter` that `source` pays, per its own frequency/anchor.</summary>
    public static DateOnly NextPayDate(IncomeSource source, DateOnly onOrAfter)
    {
        var anchor = source.AnchorDate!.Value;
        if (onOrAfter <= anchor) return anchor;

        return source.PaymentFrequency switch
        {
            "weekly" => NextIntervalDays(anchor, onOrAfter, 7),
            "bi_weekly" => NextIntervalDays(anchor, onOrAfter, 14),
            "yearly" => NextYearly(source, onOrAfter),
            _ => NextMonthly(source, onOrAfter), // "monthly" and any unrecognized value default to monthly
        };
    }

    private static DateOnly NextIntervalDays(DateOnly anchor, DateOnly onOrAfter, int intervalDays)
    {
        var daysSince = onOrAfter.DayNumber - anchor.DayNumber;
        var steps = (daysSince + intervalDays - 1) / intervalDays; // ceil
        return anchor.AddDays(steps * intervalDays);
    }

    /// <summary>Saturday rolls back 1 day, Sunday rolls back 2 days, to the preceding Friday. Anything else is unchanged.</summary>
    private static DateOnly AdjustToWeekday(DateOnly date) => date.DayOfWeek switch
    {
        DayOfWeek.Saturday => date.AddDays(-1),
        DayOfWeek.Sunday => date.AddDays(-2),
        _ => date,
    };

    private static DateOnly MaybeAdjust(IncomeSource source, DateOnly date) =>
        source.AdjustForWeekends ? AdjustToWeekday(date) : date;

    private static DateOnly NextMonthly(IncomeSource source, DateOnly onOrAfter)
    {
        var anchor = source.AnchorDate!.Value;
        var monthStart = new DateOnly(onOrAfter.Year, onOrAfter.Month, 1);
        var candidate = MaybeAdjust(source, FixedExpenseScheduling.DateInMonth(anchor.Day, monthStart));
        // Weekend adjustment only ever moves a candidate backward, so it can push an
        // on-or-after-qualifying date into the past relative to `onOrAfter` — same fix as
        // the pre-existing "already passed" case below: roll to next month instead.
        if (candidate < onOrAfter)
        {
            monthStart = monthStart.AddMonths(1);
            candidate = MaybeAdjust(source, FixedExpenseScheduling.DateInMonth(anchor.Day, monthStart));
        }
        return candidate;
    }

    private static DateOnly NextYearly(IncomeSource source, DateOnly onOrAfter)
    {
        var anchor = source.AnchorDate!.Value;
        var monthStart = new DateOnly(onOrAfter.Year, anchor.Month, 1);
        var candidate = MaybeAdjust(source, FixedExpenseScheduling.DateInMonth(anchor.Day, monthStart));
        if (candidate < onOrAfter)
        {
            monthStart = new DateOnly(onOrAfter.Year + 1, anchor.Month, 1);
            candidate = MaybeAdjust(source, FixedExpenseScheduling.DateInMonth(anchor.Day, monthStart));
        }
        return candidate;
    }

    private static List<IncomeSource> Qualifying(IReadOnlyList<IncomeSource> sources, DateOnly asOf) =>
        sources.Where(s => IsRegular(s) && IsEffectiveAt(s, asOf)).ToList();

    /// <summary>The budget's very first period, starting today. Falls back to calendar-month math when no income source has a qualifying schedule.</summary>
    public static (DateOnly Start, DateOnly End) ComputeFirst(IReadOnlyList<IncomeSource> sources, string fallbackCycle, DateOnly today, int? closeDay = null)
    {
        var qualifying = Qualifying(sources, today);
        if (qualifying.Count == 0) return BudgetPeriodDates.ComputeFirst(fallbackCycle, today);
        return (today, EndFor(qualifying, fallbackCycle, today, closeDay));
    }

    /// <summary>The period following one that ended on `prevEnd`. Falls back to calendar-month math when no income source has a qualifying schedule.</summary>
    public static (DateOnly Start, DateOnly End) ComputeNext(IReadOnlyList<IncomeSource> sources, string cycle, DateOnly prevEnd, int? closeDay = null)
    {
        var start = prevEnd.AddDays(1);
        var qualifying = Qualifying(sources, start);
        if (qualifying.Count == 0) return BudgetPeriodDates.ComputeNext(cycle, prevEnd);
        return (start, EndFor(qualifying, cycle, start, closeDay));
    }

    /// <summary>
    /// A period always starts the day after the previous one ends, so the timeline never has
    /// holes; the next payday only decides where it ends. With a monthly <paramref name="closeDay"/>
    /// the end is the day before the close-by date nearest one cycle out — the hard limit a paydays
    /// budget can never exceed. Otherwise every payday within a quarter-cycle of one full
    /// <c>cycle</c> after `start` counts as "the next payday" and the earliest wins (a spouse paid
    /// a day before you must end the period first, or her deposit would fall in the old period and
    /// vanish from the new one's numbers); paydays further out land inside the period. When any
    /// source is flagged <see cref="IncomeSource.StartsPeriod"/> only the flagged ones count.
    /// </summary>
    private static DateOnly EndFor(List<IncomeSource> qualifying, string cycle, DateOnly start, int? closeDay)
    {
        if (closeDay is { } day && cycle == "monthly") return CloseByEnd(start, day);

        var pool = StartingPool(qualifying);
        var ideal = BudgetPeriodDates.AddCycle(start, cycle);
        var window = (ideal.DayNumber - start.DayNumber) / 4;
        var candidates = pool.Select(s => NextPayDate(s, start.AddDays(1))).ToList();
        var closest = candidates.Min(d => Math.Abs(d.DayNumber - ideal.DayNumber));
        var next = candidates
            .Where(d => Math.Abs(d.DayNumber - ideal.DayNumber) <= Math.Max(window, closest))
            .OrderBy(d => d.DayNumber)
            .First();
        var end = next.AddDays(-1);
        return end < start ? start : end;
    }

    /// <summary>The sources allowed to start a period: the flagged ones, or every qualifying one when none is flagged.</summary>
    public static List<IncomeSource> StartingPool(List<IncomeSource> qualifying)
    {
        var flagged = qualifying.Where(s => s.StartsPeriod).ToList();
        return flagged.Count > 0 ? flagged : qualifying;
    }

    /// <summary>The day before the close-by date (day of month, 31 = last day) nearest one month after `start`, never before it.</summary>
    public static DateOnly CloseByEnd(DateOnly start, int closeDay)
    {
        var ideal = start.AddMonths(1);
        var best = Enumerable.Range(-1, 3)
            .Select(offset => FixedExpenseScheduling.DateInMonth(closeDay, new DateOnly(ideal.Year, ideal.Month, 1).AddMonths(offset)))
            .Where(d => d > start)
            .OrderBy(d => Math.Abs(d.DayNumber - ideal.DayNumber))
            .First();
        return best.AddDays(-1);
    }

    private const decimal MinPaycheckFraction = 0.75m;

    /// <summary>
    /// Whether a deposit is the paycheck that starts the next period: at least 75% of the
    /// planned amount of one of the person's starting paydays, and not earlier than a window
    /// (10 days, or half a short cycle) before that payday's expected date — so the mid-month
    /// paycheck and small split deposits never qualify. Nothing earlier than the day after
    /// `periodStart` can, or the period would be empty.
    /// </summary>
    public static bool QualifiesAsStartingPaycheck(
        IReadOnlyList<IncomeSource> personSources, DateOnly depositDate, decimal amount, DateOnly periodStart, string cycle)
    {
        if (depositDate <= periodStart) return false;
        var qualifying = Qualifying(personSources, depositDate);
        if (qualifying.Count == 0) return false;

        var ideal = BudgetPeriodDates.AddCycle(periodStart, cycle);
        var window = Math.Min(10, (ideal.DayNumber - periodStart.DayNumber) / 2);
        var pool = StartingPool(qualifying);
        // Unflagged pools hold every payday, so only the one nearest the ideal date may start a period.
        if (pool.Count == qualifying.Count) pool = pool.GroupBy(s => ExpectedStartDate(s, periodStart, ideal))
            .OrderBy(g => Math.Abs(g.Key.DayNumber - ideal.DayNumber)).First().ToList();

        return pool.Any(s =>
            Math.Abs(amount) >= s.DefaultAmount * MinPaycheckFraction
            && depositDate >= ExpectedStartDate(s, periodStart, ideal).AddDays(-window));
    }

    /// <summary>The source's payday nearest `ideal` among its next few after `periodStart`.</summary>
    public static DateOnly ExpectedStartDate(IncomeSource source, DateOnly periodStart, DateOnly ideal)
    {
        var date = NextPayDate(source, periodStart.AddDays(1));
        var best = date;
        for (var i = 0; i < 4; i++)
        {
            date = NextPayDate(source, date.AddDays(1));
            if (Math.Abs(date.DayNumber - ideal.DayNumber) < Math.Abs(best.DayNumber - ideal.DayNumber)) best = date;
        }
        return best;
    }

    /// <summary>
    /// Which of the already-generated `periods` (contiguous, non-overlapping, inclusive ranges)
    /// contains `date`, or null if none does. Periods are always pre-generated and stored (see
    /// <c>IBudgetProfileRepository.GetPeriodByDateAsync</c>) — this is the pure containment
    /// check a caller runs against that already-known list, not a re-derivation from scratch.
    /// </summary>
    public static (DateOnly Start, DateOnly End)? GetPeriodForDate(IReadOnlyList<(DateOnly Start, DateOnly End)> periods, DateOnly date)
    {
        foreach (var period in periods)
            if (period.Start <= date && date <= period.End) return period;
        return null;
    }
}
