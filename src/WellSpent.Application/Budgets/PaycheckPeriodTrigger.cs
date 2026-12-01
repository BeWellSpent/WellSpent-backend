using Microsoft.Extensions.Logging;
using WellSpent.Application.Notifications;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Budgets;

/// <summary>
/// Closes an open paydays period on the first qualifying starting paycheck (bank sync or entered by
/// hand), or pulls a boundary back when an earlier one turns up later. Nothing is ever lost: every
/// transaction past the new start is moved into the period that now owns its date.
/// </summary>
public sealed class PaycheckPeriodTrigger(
    IBudgetProfileRepository profiles, ITransactionRepository transactions, IFixedExpenseRepository fixedExpenses,
    TaxReserveRecalculator taxReserve, PeriodPlanSnapshotter snapshotter, NotificationDispatcher notifications,
    ILogger<PaycheckPeriodTrigger> logger)
{
    /// <summary>A pulled-back boundary may not move further than this before the period it cuts.</summary>
    private const int MoveBackWindowDays = 10;

    /// <summary>What happened (or, on a dry run, would). `DeletedIds` are the only transactions ever removed: true duplicates and bills a later period respawns.</summary>
    public sealed record Outcome(string Result, int Moved = 0, int DeletedDuplicates = 0, int KeptOverridden = 0, IReadOnlyList<Guid>? DeletedIds = null)
    {
        public IReadOnlyList<Guid> Deleted => DeletedIds ?? [];
    }

    public async Task<Outcome> TryApplyAsync(Guid profileId, Transaction deposit, CancellationToken ct, bool dryRun = false)
    {
        var outcome = await EvaluateAsync(profileId, deposit, dryRun, ct);
        logger.LogInformation(
            "period.paycheck_trigger profile_id={ProfileId} tx_id={TxId} deposit_date={Date} amount={Amount} result={Result} dry_run={DryRun} moved={Moved} deleted_duplicates={Deleted} kept_overridden={Kept}",
            profileId, deposit.Id, deposit.Date, deposit.Amount, outcome.Result, dryRun, outcome.Moved, outcome.DeletedDuplicates, outcome.KeptOverridden);
        return outcome;
    }

    private async Task<Outcome> EvaluateAsync(Guid profileId, Transaction deposit, bool dryRun, CancellationToken ct)
    {
        if (deposit.Flow != TransactionFlow.Income || deposit.Date is not { } date) return new("skipped_not_income");

        var profile = await profiles.GetByIdAsync(profileId, ct);
        if (!profile.IsPaydays) return new("skipped_not_paydays");
        if (deposit.PaymentMethodId is not { } paymentMethodId) return new("skipped_no_payment_method");

        int? personId;
        try { personId = await profiles.GetPaymentMethodBudgetPersonIdAsync(paymentMethodId, ct); }
        catch (NotFoundException) { return new("skipped_payment_method_not_found"); }
        if (personId is null) return new("skipped_no_person");

        var sources = (await profiles.ListIncomeSourcesAsync(profileId, ct) ?? []).Where(s => s.BudgetPersonId == personId).ToList();
        var amount = Math.Abs(deposit.Amount);

        BudgetPeriod latest;
        try { latest = await profiles.GetLatestPeriodAsync(profileId, ct); }
        catch (NotFoundException) { return new("skipped_no_period"); }

        if (date > latest.StartDate)
        {
            if (latest.EndConfirmed) return new("skipped_period_end_confirmed");
            if (!IncomePeriodDates.QualifiesAsStartingPaycheck(sources, date, amount, latest.StartDate, profile.Cycle)) return new("skipped_not_a_starting_paycheck");
            return await CloseAsync(profile, latest, date, dryRun, ct);
        }

        if (date == latest.StartDate) return new("skipped_already_at_boundary");
        if ((latest.StartDate.DayNumber - date.DayNumber) > MoveBackWindowDays) return new("skipped_before_move_back_window");

        var previous = (await profiles.ListPeriodsAsync(profileId, ct)).FirstOrDefault(p => p.EndDate.AddDays(1) == latest.StartDate);
        if (previous is null || date <= previous.StartDate) return new("skipped_no_previous_period");
        if (!IncomePeriodDates.QualifiesAsStartingPaycheck(sources, date, amount, previous.StartDate, profile.Cycle)) return new("skipped_not_a_starting_paycheck");
        return await MoveBackAsync(profile, previous, latest, date, dryRun, ct);
    }

    private async Task<Outcome> CloseAsync(BudgetProfile profile, BudgetPeriod latest, DateOnly date, bool dryRun, CancellationToken ct)
    {
        if (dryRun)
        {
            var preview = await RehomeAsync(latest, new BudgetPeriod { Id = Guid.Empty, BudgetProfileId = latest.BudgetProfileId, StartDate = date, EndDate = date.AddMonths(1) }, apply: false, ct);
            return preview with { Result = "would_close" };
        }

        await profiles.UpdatePeriodDatesAsync(latest.Id, latest.StartDate, date.AddDays(-1), true, ct);
        var counts = new Outcome("closed");
        var created = await BudgetPeriodRollover.CreateNextPeriodAsync(
            profiles, transactions, fixedExpenses, taxReserve, snapshotter, logger, profile, ct,
            async next => counts = (await RehomeAsync(latest, next, apply: true, ct)) with { Result = "closed" });
        await notifications.HandlePeriodCreatedAsync(created, ct);
        return counts;
    }

    private async Task<Outcome> MoveBackAsync(BudgetProfile profile, BudgetPeriod previous, BudgetPeriod latest, DateOnly date, bool dryRun, CancellationToken ct)
    {
        var moved = new BudgetPeriod { Id = latest.Id, BudgetProfileId = latest.BudgetProfileId, StartDate = date, EndDate = latest.EndDate, EndConfirmed = latest.EndConfirmed };
        if (dryRun) return (await RehomeAsync(previous, moved, apply: false, ct)) with { Result = "would_move_back" };

        await profiles.UpdatePeriodDatesAsync(previous.Id, previous.StartDate, date.AddDays(-1), true, ct);
        await profiles.UpdatePeriodDatesAsync(latest.Id, date, latest.EndDate, latest.EndConfirmed, ct);
        var counts = (await RehomeAsync(previous, moved, apply: true, ct)) with { Result = "moved_back" };

        // The pulled-back start can move the expected end out; the days it gained still owe their bills.
        if (!latest.EndConfirmed)
        {
            var sources = await profiles.ListIncomeSourcesAsync(profile.Id, ct) ?? [];
            var newEnd = IncomePeriodDates.ComputeNext(sources, profile.Cycle, date.AddDays(-1), profile.PeriodCloseDay).End;
            if (newEnd > latest.EndDate)
            {
                await profiles.UpdatePeriodDatesAsync(latest.Id, date, newEnd, false, ct);
                await BudgetPeriodRollover.SpawnFixedExpensesAsync(profiles, transactions, fixedExpenses, logger, profile, latest.Id, latest.EndDate.AddDays(1), newEnd, ct);
            }
        }
        return counts;
    }

    /// <summary>Ops-only: puts the boundary between two adjacent closed periods at `newStart` (earlier or later), moving every transaction to the period that now owns its date. Same loss rules as the live trigger.</summary>
    public async Task<Outcome> RealignBoundaryAsync(BudgetPeriod previous, BudgetPeriod next, DateOnly newStart, bool dryRun, CancellationToken ct)
    {
        if (newStart == next.StartDate) return new("skipped_already_at_boundary");
        if (previous.EndDate.AddDays(1) != next.StartDate || newStart <= previous.StartDate || newStart > next.EndDate) return new("skipped_periods_not_adjacent");

        Outcome outcome;
        if (newStart < next.StartDate)
        {
            var moved = new BudgetPeriod { Id = next.Id, BudgetProfileId = next.BudgetProfileId, StartDate = newStart, EndDate = next.EndDate, EndConfirmed = next.EndConfirmed };
            if (!dryRun)
            {
                await profiles.UpdatePeriodDatesAsync(previous.Id, previous.StartDate, newStart.AddDays(-1), previous.EndConfirmed, ct);
                await profiles.UpdatePeriodDatesAsync(next.Id, newStart, next.EndDate, next.EndConfirmed, ct);
            }
            outcome = await RehomeAsync(previous, moved, apply: !dryRun, ct);
        }
        else
        {
            if (!dryRun)
            {
                await profiles.UpdatePeriodDatesAsync(previous.Id, previous.StartDate, newStart.AddDays(-1), previous.EndConfirmed, ct);
                await profiles.UpdatePeriodDatesAsync(next.Id, newStart, next.EndDate, next.EndConfirmed, ct);
            }
            outcome = await RehomeForwardAsync(next, previous, newStart, apply: !dryRun, ct);
        }

        logger.LogInformation(
            "period.boundary_realigned profile_id={ProfileId} previous_period_id={PreviousId} next_period_id={NextId} old_start={Old} new_start={New} dry_run={DryRun} moved={Moved} deleted_duplicates={Deleted} kept={Kept}",
            next.BudgetProfileId, previous.Id, next.Id, next.StartDate, newStart, dryRun, outcome.Moved, outcome.DeletedDuplicates, outcome.KeptOverridden);
        return outcome with { Result = dryRun ? "would_realign" : "realigned" };
    }

    /// <summary>The boundary moved later: everything in `from` dated before `newStart` goes back to `to`. App-generated carry-over rows stay with the period that created them.</summary>
    private async Task<Outcome> RehomeForwardAsync(BudgetPeriod from, BudgetPeriod to, DateOnly newStart, bool apply, CancellationToken ct)
    {
        var inFrom = await transactions.ListTransactionsAsync(from.Id, null, null, null, ct) ?? [];
        var inTo = await transactions.ListTransactionsAsync(to.Id, null, null, null, ct) ?? [];
        int moved = 0, kept = 0;
        var deleted = new List<Guid>();

        foreach (var tx in inFrom.Where(t => t.Date is { } d && d < newStart))
        {
            if (tx.PeriodOverridden || tx.CarriedFromBudgetPeriodId is not null)
            {
                kept++;
                logger.LogInformation("period.rehome profile_id={ProfileId} period_id={PeriodId} tx_id={TxId} reason=kept_overridden_or_carried", from.BudgetProfileId, from.Id, tx.Id);
                continue;
            }

            var unpaidBill = tx.TransactionTypeId == 1 && !tx.IsPaid && tx.FixedExpenseId is not null;
            if (unpaidBill && inTo.Any(o => o.FixedExpenseId == tx.FixedExpenseId && o.Date == tx.Date))
            {
                if (apply) await transactions.DeleteTransactionAsync(tx.Id, from.Id, ct);
                deleted.Add(tx.Id);
                logger.LogInformation("period.rehome profile_id={ProfileId} period_id={PeriodId} tx_id={TxId} reason=deleted_duplicate applied={Applied}", from.BudgetProfileId, from.Id, tx.Id, apply);
                continue;
            }

            if (apply) await transactions.ReassignPeriodAsync(tx.Id, to.Id, ct);
            moved++;
            logger.LogInformation("period.rehome profile_id={ProfileId} period_id={PeriodId} tx_id={TxId} to_period_id={ToPeriodId} reason=moved_back_in_time applied={Applied}", from.BudgetProfileId, from.Id, tx.Id, to.Id, apply);
        }

        logger.LogInformation("period.rehome_summary profile_id={ProfileId} from_period_id={FromId} to_period_id={ToId} moved={Moved} deleted={Deleted} kept={Kept} applied={Applied}",
            from.BudgetProfileId, from.Id, to.Id, moved, deleted.Count, kept, apply);
        return new("rehomed", moved, deleted.Count, kept, deleted);
    }

    /// <summary>Moves everything dated on or after `to.StartDate` out of `from`, and deletes only a true duplicate of an unpaid bill or one past `to`'s end that its template will respawn. `apply: false` only counts.</summary>
    private async Task<Outcome> RehomeAsync(BudgetPeriod from, BudgetPeriod to, bool apply, CancellationToken ct)
    {
        var inFrom = await transactions.ListTransactionsAsync(from.Id, null, null, null, ct) ?? [];
        var inTo = to.Id == Guid.Empty ? [] : await transactions.ListTransactionsAsync(to.Id, null, null, null, ct) ?? [];
        int moved = 0, kept = 0;
        var deleted = new List<Guid>();

        foreach (var tx in inFrom.Where(t => t.Date is { } d && d >= to.StartDate))
        {
            if (tx.PeriodOverridden)
            {
                kept++;
                logger.LogInformation("period.rehome profile_id={ProfileId} period_id={PeriodId} tx_id={TxId} reason=kept_overridden", from.BudgetProfileId, from.Id, tx.Id);
                continue;
            }

            var unpaidBill = tx.TransactionTypeId == 1 && !tx.IsPaid && tx.FixedExpenseId is not null;
            if (unpaidBill)
            {
                var duplicate = inTo.Any(o => o.FixedExpenseId == tx.FixedExpenseId && o.Date == tx.Date);
                if (duplicate || tx.Date > to.EndDate)
                {
                    if (apply) await transactions.DeleteTransactionAsync(tx.Id, from.Id, ct);
                    deleted.Add(tx.Id);
                    logger.LogInformation("period.rehome profile_id={ProfileId} period_id={PeriodId} tx_id={TxId} reason={Reason} applied={Applied}",
                        from.BudgetProfileId, from.Id, tx.Id, duplicate ? "deleted_duplicate" : "deleted_beyond_new_end_respawns", apply);
                    continue;
                }
            }

            if (apply) await transactions.ReassignPeriodAsync(tx.Id, to.Id, ct);
            moved++;
            logger.LogInformation("period.rehome profile_id={ProfileId} period_id={PeriodId} tx_id={TxId} to_period_id={ToPeriodId} reason=moved applied={Applied}",
                from.BudgetProfileId, from.Id, tx.Id, to.Id, apply);
        }

        logger.LogInformation("period.rehome_summary profile_id={ProfileId} from_period_id={FromId} to_period_id={ToId} moved={Moved} deleted={Deleted} kept_overridden={Kept} applied={Applied}",
            from.BudgetProfileId, from.Id, to.Id, moved, deleted.Count, kept, apply);
        return new("rehomed", moved, deleted.Count, kept, deleted);
    }
}
