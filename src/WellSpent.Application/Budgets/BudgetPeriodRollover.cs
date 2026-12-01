using Microsoft.Extensions.Logging;
using WellSpent.Application.FixedExpenses;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Budgets;

/// <summary>Shared period-rollover core (createNextPeriod) used by CreateBudgetProfile and CreateBudgetPeriod. Period-created notification stays deferred — Notification dispatch isn't wired anywhere in this port yet.</summary>
public static class BudgetPeriodRollover
{
    public static async Task<BudgetPeriod> CreateNextPeriodAsync(
        IBudgetProfileRepository profiles, ITransactionRepository transactions, IFixedExpenseRepository fixedExpenses,
        TaxReserveRecalculator taxReserve, PeriodPlanSnapshotter snapshotter, ILogger logger, BudgetProfile profile, CancellationToken ct,
        Func<BudgetPeriod, Task>? rehome = null)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        BudgetPeriod? latest = null;
        try
        {
            latest = await profiles.GetLatestPeriodAsync(profile.Id, ct);
        }
        catch (NotFoundException)
        {
            // No previous period — first period for this profile.
        }

        // Full, unfiltered history — IncomePeriodDates does its own point-in-time
        // resolution against whichever reference date it's given, so a superseded
        // schedule version still needs to be visible to it. Also reused below for
        // the recurring-income prefill, which filters this same list itself.
        var sources = await profiles.ListIncomeSourcesAsync(profile.Id, ct) ?? [];

        DateOnly start, end;
        if (latest is null)
        {
            (start, end) = profile.IsPaydays
                ? IncomePeriodDates.ComputeFirst(sources, profile.Cycle, today, profile.PeriodCloseDay)
                : BudgetPeriodDates.ComputeFirst(profile.Cycle, today);
        }
        else if (latest.EndDate >= today)
        {
            // Idempotency: latest period is still active, nothing to create.
            return latest;
        }
        else
        {
            // Before anything below changes the plan (ended payment plans deactivate). An early close
            // snapshots after its transactions are re-homed, so the plan matches what the period kept.
            if (rehome is null) await snapshotter.SnapshotAsync(latest, ct);
            (start, end) = profile.IsPaydays
                ? IncomePeriodDates.ComputeNext(sources, profile.Cycle, latest.EndDate, profile.PeriodCloseDay)
                : BudgetPeriodDates.ComputeNext(profile.Cycle, latest.EndDate);
        }

        var period = await profiles.CreatePeriodAsync(new BudgetPeriod
        {
            BudgetProfileId = profile.Id,
            StartDate = start,
            EndDate = end,
            NeedsReview = latest is not null,
            EndConfirmed = !profile.IsPaydays,
        }, ct);

        if (latest is { EndConfirmed: false })
        {
            // The close-by day arrived with no qualifying paycheck: the expected end becomes the real one.
            await profiles.UpdatePeriodDatesAsync(latest.Id, latest.StartDate, latest.EndDate, true, ct);
        }

        if (rehome is not null && latest is not null)
        {
            // Before the bills below spawn, so they see what moved and skip those dates.
            await rehome(period);
            await snapshotter.SnapshotAsync(latest, ct);
        }

        if (latest is not null)
        {
            // Current + previous both stay editable — only the period before
            // that (two-or-more cycles old) archives. Best-effort: log-and-continue,
            // not a request failure, matching the rest of this method.
            try
            {
                var existing = await profiles.ListPeriodsAsync(profile.Id, ct);
                var toArchive = existing
                    .Where(p => p.StartDate < latest.StartDate && !p.IsArchived)
                    .OrderByDescending(p => p.StartDate)
                    .FirstOrDefault();
                if (toArchive is not null)
                {
                    await profiles.ArchivePeriodAsync(toArchive.Id, ct);
                }
            }
            catch
            {
                // Best-effort, matching Go.
            }
        }

        // Pre-fill recurring income sources as entries.
        foreach (var src in sources.Where(s => s.Recurring && s.EffectiveTo is null))
        {
            try
            {
                await profiles.CreateIncomeEntryAsync(new IncomeEntry
                {
                    BudgetPeriodId = period.Id,
                    IncomeSourceId = src.Id,
                    BudgetPersonId = src.BudgetPersonId,
                    Name = src.Name,
                    Amount = src.DefaultAmount,
                }, ct);
            }
            catch (Exception ex)
            {
                // The period opens with less income than the user expects,
                // which silently inflates every "remaining to allocate" figure.
                logger.LogError(ex, "period_rollover.income_prefill_failed income_source_id={IncomeSourceId} period_id={PeriodId}", src.Id, period.Id);
            }
        }

        // Recalculate per-person tax reserve entries.
        try
        {
            await taxReserve.RecalculateAsync(profile.Id, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "period_rollover.tax_reserve_recalc_failed profile_id={ProfileId}", profile.Id);
        }

        await SpawnFixedExpensesAsync(profiles, transactions, fixedExpenses, logger, profile, period.Id, start, end, ct);

        // Spawn savings-source transactions for the new period.
        var savingsSources = await profiles.ListSavingsSourcesAsync(profile.Id, ct);
        foreach (var src in savingsSources.Where(s => s.PaymentMethodId is not null && s.PaymentDays.Length > 0))
        {
            await SavingsTransactionSpawning.SpawnAsync(profiles, transactions, logger, profile.Id, src, ct);
        }

        if (latest is not null)
        {
            await PeriodCarryover.ApplyAsync(profiles, transactions, logger, profile, latest, period, ct);
        }

        // HOOK: period-created notification.

        return period;
    }

    /// <summary>
    /// Spawns the fixed-expense bills due inside [start, end] into `periodId`, skipping any whose date already has one — only
    /// expenses whose due date falls inside the range (periods can span two months). WEEK-unit expenses use a separate per-date
    /// path since a period can hold several. Also used to fill in days a period gained when its end moved out.
    /// </summary>
    public static async Task SpawnFixedExpensesAsync(
        IBudgetProfileRepository profiles, ITransactionRepository transactions, IFixedExpenseRepository fixedExpenses,
        ILogger logger, BudgetProfile profile, Guid periodId, DateOnly start, DateOnly end, CancellationToken ct)
    {
        var activePaymentMethodIds = await ActivePaymentMethodIdsAsync(transactions, profile.Id, logger, ct);
        List<Domain.Entities.FixedExpense> activeFixedExpenses;
        try
        {
            activeFixedExpenses = await fixedExpenses.ListAsync(profile.Id, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "period_rollover.list_fixed_expenses_failed profile_id={ProfileId}", profile.Id);
            activeFixedExpenses = [];
        }
        foreach (var fe in activeFixedExpenses)
        {
            try
            {
                if (fe.EndDate is { } endDate && start > endDate)
                {
                    // A finished payment plan keeps spawning bills the user no longer owes.
                    await fixedExpenses.DeactivateAsync(fe.Id, profile.Id, ct);
                    continue;
                }
                if (FixedExpenseScheduling.IsWeekUnit(fe))
                {
                    await FixedExpenseSpawning.SpawnWeeklyOccurrencesAsync(
                        transactions, fixedExpenses, fe, periodId, start, end, activePaymentMethodIds, ct);
                    continue;
                }
                foreach (var dueDate in FixedExpenseScheduling.DueDatesInPeriod(fe, start, end))
                {
                    if (fe.EndDate is { } lastPayment && dueDate > lastPayment) continue;
                    if (await fixedExpenses.HasTransactionOnDateAsync(fe.Id, dueDate, ct)) continue;

                    await transactions.CreateTransactionAsync(new Transaction
                    {
                        Name = fe.Name,
                        Amount = fe.PlannedAmount,
                        PlannedAmount = fe.PlannedAmount,
                        Date = dueDate,
                        BudgetPeriodId = periodId,
                        CategoryId = fe.CategoryId,
                        PaymentMethodId = FixedExpenseSpawning.LivePaymentMethod(fe.PaymentMethodId, activePaymentMethodIds),
                        TransactionTypeId = 1,
                        FixedExpenseId = fe.Id,
                        Flow = fe.Flow ?? TransactionFlow.Spend,
                    }, ct);
                }
            }
            catch (Exception ex)
            {
                // A bill the user owes this period simply never appears.
                logger.LogError(ex, "period_rollover.fixed_expense_spawn_failed fixed_expense_id={FixedExpenseId} period_id={PeriodId}", fe.Id, periodId);
            }
        }
    }

    /// <summary>Payment methods a spawned bill may be attributed to. Null on failure, which LivePaymentMethod reads as "don't second-guess the template" — losing attribution on every bill in a period because one lookup failed would be worse than the problem this guards against.</summary>
    private static async Task<HashSet<Guid>?> ActivePaymentMethodIdsAsync(
        ITransactionRepository transactions, Guid profileId, ILogger logger, CancellationToken ct)
    {
        try
        {
            var methods = await transactions.ListPaymentMethodsAsync(profileId, ct);
            return methods.Select(m => m.Id).ToHashSet();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "period_rollover.list_payment_methods_failed profile_id={ProfileId}", profileId);
            return null;
        }
    }
}
