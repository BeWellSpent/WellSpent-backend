using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Application.FixedExpenses;
using WellSpent.Application.Reports;
using WellSpent.Application.TransactionReviews;
using WellSpent.Application.Transactions;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.FixedExpenses;

public sealed class FixedExpenseService(
    BudgetAccessGuard access,
    IFixedExpenseRepository fixedExpenses,
    IBudgetProfileRepository profiles,
    ITransactionRepository transactions,
    ITransactionReviewRepository reviews,
    ILogger<FixedExpenseService> logger,
    IUserRepository users)
{
    public async Task<CreateFixedExpenseResult> CreateFixedExpense(Guid userId, Guid budgetProfileId, FixedExpenseFields fields, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);
        await access.EnsureCategoryUsableAsync(fields.CategoryId, budgetProfileId, userId, ct);
        await access.EnsurePaymentMethodInBudgetAsync(fields.PaymentMethodId, budgetProfileId, ct);

        var (fe, tx) = await FixedExpenseCreation.CreateAndSpawnAsync(
            fixedExpenses, profiles, transactions, budgetProfileId, fields, ct);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var amountPaid = await FixedExpensePayoff.AmountPaidAsync(fixedExpenses, fe, ct);
        return new CreateFixedExpenseResult(
            FixedExpenseMapping.ToDto(fe, today, amountPaid), tx is null ? null : TransactionMapping.ToDto(tx));
    }

    public async Task<CreateFixedExpenseFromTransactionResult> CreateFixedExpenseFromTransaction(Guid userId, Guid transactionId, Guid budgetPeriodId, string rawName, DateOnly? anchorDate, string? frequencyUnit, int intervalMonths, int intervalWeeks, int dayOfWeek, CancellationToken ct)
    {
        var period = await profiles.GetPeriodByIdAsync(budgetPeriodId, ct);
        await access.EnsureCollaboratorOrAboveAsync(period.BudgetProfileId, userId, ct);
        var tx = await transactions.GetTransactionAsync(transactionId, ct);
        if (tx.BudgetPeriodId != budgetPeriodId)
        {
            throw new NotFoundException("transaction", transactionId.ToString());
        }
        if (tx.TransactionTypeId == 1)
        {
            throw new AppValidationException("only a variable transaction can become a fixed expense");
        }
        if (tx.Amount <= 0)
        {
            throw new AppValidationException("only a spend can become a fixed expense");
        }

        var existingReview = await reviews.GetByTransactionIdAsync(transactionId, ct);
        if (existingReview is not null && existingReview.Status != "dismissed")
        {
            throw new AppValidationException("this transaction is already matched to a fixed expense");
        }

        var name = string.IsNullOrEmpty(rawName) ? tx.Name ?? "" : rawName;
        var fields = new FixedExpenseFields(
            name, Money.FromDecimal(tx.Amount), tx.CategoryId, tx.PaymentMethodId,
            0, intervalMonths, anchorDate, frequencyUnit,
            intervalWeeks, dayOfWeek, null, 0);

        var (fe, spawned) = await FixedExpenseCreation.CreateAndSpawnAsync(
            fixedExpenses, profiles, transactions, period.BudgetProfileId, fields, ct);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        // No transaction spawned this period (e.g. a future anchor date) — nothing to match against yet. The source transaction is left as-is.
        if (spawned is null)
        {
            var amountPaidNoSpawn = await FixedExpensePayoff.AmountPaidAsync(fixedExpenses, fe, ct);
            return new CreateFixedExpenseFromTransactionResult(FixedExpenseMapping.ToDto(fe, today, amountPaidNoSpawn), TransactionMapping.ToDto(tx));
        }

        var review = await reviews.UpsertAsync(budgetPeriodId, transactionId, spawned.Id, 100.0m, ct);
        await TransactionReviewConfirmation.ConfirmTransactionMatchAsync(
            transactions, fixedExpenses, reviews, profiles, review, period.BudgetProfileId, logger, ct);

        var updated = await transactions.GetTransactionAsync(transactionId, ct);
        var amountPaid = await FixedExpensePayoff.AmountPaidAsync(fixedExpenses, fe, ct);
        return new CreateFixedExpenseFromTransactionResult(FixedExpenseMapping.ToDto(fe, today, amountPaid), TransactionMapping.ToDto(updated));
    }

    public async Task<CreateInstallmentPlanResult> CreateInstallmentPlan(Guid userId, Guid transactionId, Guid budgetPeriodId, DateOnly firstPaymentDate, int totalPayments, DateOnly? rawEndDate, CancellationToken ct)
    {
        if (totalPayments < 2)
        {
            throw new AppValidationException("an installment plan needs at least 2 payments");
        }

        var period = await profiles.GetPeriodByIdAsync(budgetPeriodId, ct);
        await access.EnsureCollaboratorOrAboveAsync(period.BudgetProfileId, userId, ct);

        var tx = await transactions.GetTransactionAsync(transactionId, ct);
        if (tx.BudgetPeriodId != budgetPeriodId)
        {
            throw new NotFoundException("transaction", transactionId.ToString());
        }
        if (tx.InstallmentFixedExpenseId is not null)
        {
            throw new AppValidationException("this transaction is already an installment plan");
        }
        if (tx.TransactionTypeId == 1)
        {
            throw new AppValidationException("only a variable transaction can be split into installments");
        }
        if (tx.Amount <= 0)
        {
            // A received amount is stored negative — splitting money that came in across future payments is not a thing.
            throw new AppValidationException("only a spend can be split into installments");
        }

        var endDate = rawEndDate ?? InstallmentMath.InstallmentEndDate(firstPaymentDate, totalPayments);
        if (endDate < firstPaymentDate)
        {
            throw new AppValidationException("the plan cannot end before its first payment");
        }

        var fields = new FixedExpenseFields(
            tx.Name ?? "", Money.FromDecimal(InstallmentMath.InstallmentAmount(tx.Amount, totalPayments)),
            tx.CategoryId, tx.PaymentMethodId, 0, 1, firstPaymentDate, "month", 1, 1, endDate, totalPayments);

        var (fe, _) = await FixedExpenseCreation.CreateAndSpawnAsync(
            fixedExpenses, profiles, transactions, period.BudgetProfileId, fields, ct, isInstallmentPlan: true);

        var updated = await transactions.SetInstallmentPlanAsync(transactionId, budgetPeriodId, fe.Id, ct);

        var amountPaid = await FixedExpensePayoff.AmountPaidAsync(fixedExpenses, fe, ct);
        return new CreateInstallmentPlanResult(
            FixedExpenseMapping.ToDto(fe, DateOnly.FromDateTime(DateTime.UtcNow), amountPaid), TransactionMapping.ToDto(updated));
    }

    public async Task DeleteFixedExpense(Guid userId, Guid id, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);

        var fe = await fixedExpenses.GetByIdAsync(id, ct);
        if (fe.BudgetProfileId != budgetProfileId)
        {
            throw new ForbiddenException("access denied");
        }

        // Only the open period's unpaid rows go; earlier periods keep theirs. Imports matched to a row that goes count again.
        try
        {
            var ids = await fixedExpenses.ListUnpaidTransactionIdsAsync(id, budgetProfileId, ct);
            var restored = await transactions.RestoreExcludedImportsMatchedToAsync(ids, ct);
            await fixedExpenses.DeleteUnpaidTransactionsAsync(id, budgetProfileId, ct);
            logger.LogInformation("fixed_expense.delete_cleaned fixed_expense_id={FixedExpenseId} profile_id={ProfileId} removed={Removed} restored_imports={Restored}",
                id, budgetProfileId, ids.Count, restored);
        }
        catch (Exception ex)
        {
            // A deactivated template's unpaid bill stays on the period.
            logger.LogError(ex, "fixed_expense.delete_cleanup_failed fixed_expense_id={FixedExpenseId} profile_id={ProfileId}", id, budgetProfileId);
        }

        await fixedExpenses.DeactivateAsync(id, budgetProfileId, ct);
    }

    public async Task<TransactionDto> DeleteInstallmentPlan(Guid userId, Guid transactionId, Guid budgetPeriodId, CancellationToken ct)
    {
        var period = await profiles.GetPeriodByIdAsync(budgetPeriodId, ct);
        await access.EnsureCollaboratorOrAboveAsync(period.BudgetProfileId, userId, ct);

        var tx = await transactions.GetTransactionAsync(transactionId, ct);
        if (tx.InstallmentFixedExpenseId is not { } feId)
        {
            throw new AppValidationException("this transaction is not an installment plan");
        }

        var spawned = await transactions.ListByFixedExpenseAsync(feId, ct);
        if (spawned.Any(p => p.IsPaid))
        {
            throw new AppValidationException("this plan already has a payment marked paid; unmark it before undoing the split");
        }

        var updated = await transactions.ClearInstallmentPlanAsync(transactionId, budgetPeriodId, ct);
        await transactions.DeleteByFixedExpenseAsync(feId, ct);
        // Deactivate, not a hard delete — matches how fixed expenses are removed everywhere else.
        await fixedExpenses.DeactivateAsync(feId, period.BudgetProfileId, ct);

        return TransactionMapping.ToDto(updated);
    }

    public async Task<FixedExpenseProjectionDto> GetFixedExpenseProjection(Guid userId, Guid budgetProfileId, bool focusedView = false, CancellationToken ct = default)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        if (!ReportRules.IsPro(await users.GetByIdAsync(userId, ct)))
        {
            logger.LogInformation("fixed-expense projection locked budgetProfileId={BudgetProfileId} userId={UserId}", budgetProfileId, userId);
            return new FixedExpenseProjectionDto(null, true);
        }

        var focusedPersonId = await FocusedPerson.ResolveAsync(profiles, budgetProfileId, userId, focusedView, ct);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var projection = (await fixedExpenses.ListAsync(budgetProfileId, ct, focusedPersonId) ?? [])
            .Where(fe => IsPlan(fe) && fe.EndDate is { } end && end >= today)
            .GroupBy(fe => new DateOnly(fe.EndDate!.Value.Year, fe.EndDate.Value.Month, 1))
            .OrderBy(g => g.Key)
            .Take(ProjectionMonths)
            .Select(g => new FixedExpenseDropDto(g.Key, Money.FromDecimal(g.Sum(fe => fe.PlannedAmount)), g.Select(fe => fe.Name).ToList()))
            .ToList();
        return new FixedExpenseProjectionDto(projection, false);
    }

    public async Task<List<FixedExpenseDto>> ListFixedExpenses(Guid userId, Guid budgetProfileId, bool focusedView = false, CancellationToken ct = default)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);

        var focusedPersonId = await FocusedPerson.ResolveAsync(profiles, budgetProfileId, userId, focusedView, ct);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var rows = await fixedExpenses.ListAsync(budgetProfileId, ct, focusedPersonId);
        var dtos = new List<FixedExpenseDto>(rows.Count);
        foreach (var fe in rows)
        {
            var amountPaid = await FixedExpensePayoff.AmountPaidAsync(fixedExpenses, fe, ct);
            dtos.Add(FixedExpenseMapping.ToDto(fe, today, amountPaid));
        }
        return dtos;
    }

    public async Task<PayFixedExpenseInFullResult> PayFixedExpenseInFull(Guid userId, Guid budgetProfileId, Guid fixedExpenseId, decimal amount, DateOnly paidDate, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);

        var fe = await fixedExpenses.GetByIdAsync(fixedExpenseId, ct);
        if (fe.BudgetProfileId != budgetProfileId)
        {
            throw new ForbiddenException("access denied");
        }
        if (fe.TotalPayments is not { } total || total <= 0)
        {
            throw new AppValidationException("this fixed expense has no payment plan to pay off");
        }

        var existing = await fixedExpenses.GetTransactionAsync(fe.Id, budgetProfileId, ct);

        Transaction tx;
        if (existing is not null && !existing.IsPaid && existing.BudgetPeriodId is { } existingPeriodId)
        {
            tx = await FixedExpensePaymentSync.MarkPaidAsync(
                transactions, fixedExpenses, existing.Id, existingPeriodId, amount, paidDate,
                autoSyncTemplate: false, logger, ct);
        }
        else
        {
            var period = await profiles.GetLatestPeriodAsync(budgetProfileId, ct);
            tx = await transactions.CreateTransactionAsync(new Transaction
            {
                Name = fe.Name,
                Amount = amount,
                PlannedAmount = amount,
                Date = paidDate,
                PaidDate = paidDate,
                IsPaid = true,
                BudgetPeriodId = period.Id,
                CategoryId = fe.CategoryId,
                PaymentMethodId = fe.PaymentMethodId,
                TransactionTypeId = 1,
                FixedExpenseId = fe.Id,
                Flow = fe.Flow ?? TransactionFlow.Spend,
            }, ct);

            await FixedExpensePayoff.CheckAndApplyAsync(fixedExpenses, transactions, tx, fe, paidDate, logger, ct);
        }

        var updatedFe = await fixedExpenses.GetByIdAsync(fe.Id, ct);
        var amountPaid = await FixedExpensePayoff.AmountPaidAsync(fixedExpenses, updatedFe, ct);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        logger.LogInformation(
            "fixed_expense.pay_in_full fixed_expense_id={FixedExpenseId} transaction_id={TransactionId} amount={Amount} paid_date={PaidDate}",
            fe.Id, tx.Id, amount, paidDate);

        return new PayFixedExpenseInFullResult(TransactionMapping.ToDto(tx), FixedExpenseMapping.ToDto(updatedFe, today, amountPaid));
    }

    public async Task<FixedExpenseDto> UpdateFixedExpense(Guid userId, Guid id, Guid budgetProfileId, FixedExpenseFields fields, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);
        await access.EnsureCategoryUsableAsync(fields.CategoryId, budgetProfileId, userId, ct);
        await access.EnsurePaymentMethodInBudgetAsync(fields.PaymentMethodId, budgetProfileId, ct);

        var entity = FixedExpenseNormalization.BuildEntity(fields);
        entity.Id = id;
        entity.BudgetProfileId = budgetProfileId;
        var fe = await fixedExpenses.UpdateAsync(entity, ct);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var amountPaid = await FixedExpensePayoff.AmountPaidAsync(fixedExpenses, fe, ct);

        if (FixedExpenseScheduling.IsWeekUnit(fe))
        {
            return FixedExpenseMapping.ToDto(fe, today, amountPaid);
        }

        BudgetPeriod period;
        try
        {
            period = await profiles.GetLatestPeriodAsync(budgetProfileId, ct);
        }
        catch (NotFoundException)
        {
            return FixedExpenseMapping.ToDto(fe, today, amountPaid);
        }

        var startDate = period.StartDate;

        if (FixedExpenseScheduling.DueDateInPeriod(fe, startDate, period.EndDate) is not { } txDate)
        {
            try
            {
                var ids = await fixedExpenses.ListUnpaidTransactionIdsAsync(fe.Id, budgetProfileId, ct);
                await transactions.RestoreExcludedImportsMatchedToAsync(ids, ct);
                await fixedExpenses.DeleteUnpaidTransactionsAsync(fe.Id, budgetProfileId, ct);
            }
            catch (Exception ex)
            {
                // A stale unpaid bill outlives the template change that should have replaced it.
                logger.LogError(ex, "fixed_expense.update_cleanup_failed fixed_expense_id={FixedExpenseId} profile_id={ProfileId}", fe.Id, budgetProfileId);
            }
            return FixedExpenseMapping.ToDto(fe, today, amountPaid);
        }

        // Asks whether the bill exists at all, not whether it is unpaid — the
        // narrower question made an already-paid bill look absent and spawned
        // a duplicate (issue #62).
        var existing = await fixedExpenses.GetTransactionAsync(fe.Id, budgetProfileId, ct);

        if (existing is null)
        {
            // No existing transaction — the expense just became due.
            try
            {
                await transactions.CreateTransactionAsync(new Transaction
                {
                    Name = fe.Name,
                    Amount = fe.PlannedAmount,
                    PlannedAmount = fe.PlannedAmount,
                    Date = txDate,
                    BudgetPeriodId = period.Id,
                    CategoryId = fe.CategoryId,
                    PaymentMethodId = fe.PaymentMethodId,
                    TransactionTypeId = 1,
                    FixedExpenseId = fe.Id,
                    Flow = fe.Flow ?? TransactionFlow.Spend,
                }, ct);
            }
            catch (Exception ex)
            {
                // A bill the user owes this period simply never appears.
                logger.LogError(ex, "fixed_expense.update_spawn_failed fixed_expense_id={FixedExpenseId} period_id={PeriodId}", fe.Id, period.Id);
            }
        }
        else if (existing.IsPaid)
        {
            // Settled: only the descriptive fields follow the template. Amount
            // and the paid flag stay as recorded.
            try
            {
                await fixedExpenses.UpdatePaidTransactionFromFixedExpenseAsync(
                    fe.Id, budgetProfileId, fe.Name, fe.CategoryId, fe.PaymentMethodId, ct, fe.Flow);
                await FixedExpenseReviewRefresh.RefreshForMatchedTransactionAsync(reviews, transactions, existing.Id, fe, logger, ct);
            }
            catch (Exception ex)
            {
                // The paid row keeps the old category/payment method while the template shows the new one.
                logger.LogError(ex, "fixed_expense.update_paid_sync_failed fixed_expense_id={FixedExpenseId}", fe.Id);
            }
        }
        else
        {
            try
            {
                await fixedExpenses.UpdateTransactionFromFixedExpenseAsync(
                    fe.Id, budgetProfileId, fe.Name, fe.PlannedAmount, fe.CategoryId, fe.PaymentMethodId, txDate, ct, fe.Flow);
                await FixedExpenseReviewRefresh.RefreshForMatchedTransactionAsync(reviews, transactions, existing.Id, fe, logger, ct);
            }
            catch (Exception ex)
            {
                // The current period keeps the old amount while the template shows the new one.
                logger.LogError(ex, "fixed_expense.update_unpaid_sync_failed fixed_expense_id={FixedExpenseId}", fe.Id);
            }
        }

        return FixedExpenseMapping.ToDto(fe, today, amountPaid);
    }

    private const int ProjectionMonths = 6;

    

    /// <summary>A template is a plan when it ends: installments, a payment count, or an end date.</summary>
    internal static bool IsPlan(FixedExpense fe) => fe.IsInstallmentPlan || (fe.TotalPayments ?? 0) > 0 || fe.EndDate is not null;
}

public sealed record CreateFixedExpenseResult(FixedExpenseDto Expense, TransactionDto? Transaction);

/// <summary>Mirrors Go's CreateFixedExpense — see FixedExpenseCreation for the create-then-spawn logic shared with CreateInstallmentPlan.</summary>

public sealed record CreateFixedExpenseFromTransactionResult(FixedExpenseDto Expense, TransactionDto Transaction);

/// <summary>
/// Deferred from B5 batch 5 (Installment plans + Fixed expenses) because it
/// drives the TransactionReview confirm flow end to end — that flow is the
/// RPC's whole purpose, not a best-effort side effect of it. Mirrors Go's
/// BudgetProfileService.CreateFixedExpenseFromTransaction, with one
/// deliberate simplification: Go calls its own CreateFixedExpense (which
/// re-runs the collaborator-or-above check it already just ran), where this
/// calls FixedExpenseCreation.CreateAndSpawnAsync directly — the shared
/// create-then-spawn helper CreateFixedExpense/CreateInstallmentPlan already
/// use, with this RPC's own access check run exactly once.
/// </summary>

public sealed record CreateInstallmentPlanResult(FixedExpenseDto Expense, TransactionDto Transaction);

/// <summary>
/// Mirrors Go's CreateInstallmentPlan exactly, including its two most
/// deliberate decisions: scoped by profile (EnsureCollaboratorOrAboveAsync),
/// not by period, so it's explicitly allowed on an archived period — realising
/// later that a purchase was financed is the normal case; and the plan is
/// created before the transaction is excluded/linked, not transactionally —
/// a failure between the two leaves a visible plan next to a still-counting
/// purchase, which the user can see and resolve, rather than a silently
/// excluded transaction with nothing to explain it.
/// </summary>

/// <summary>
/// Reverses CreateInstallmentPlan: the plan and every payment it spawned are
/// deleted, and the original purchase counts again. Refused once any payment
/// has been marked paid — real recorded spend, and losing it to an undo is
/// worse than making the user unmark it first (also stops this becoming a
/// way to delete transactions out of an archived period). The link is
/// cleared BEFORE the plan is deleted: a mid-way failure then leaves a
/// counting purchase beside a still-live plan, visible and fixable, rather
/// than an excluded transaction pointing at nothing.
/// </summary>

public sealed record FixedExpenseDropDto(DateOnly EndsOn, Money Amount, List<string> Names);

public sealed record FixedExpenseProjectionDto(List<FixedExpenseDropDto>? Projection, bool Locked);

/// <summary>When the fixed baseline drops as payment plans end, grouped by month (Pro only).</summary>

public sealed record PayFixedExpenseInFullResult(TransactionDto Transaction, FixedExpenseDto Expense);

/// <summary>
/// Settles a payment plan's remaining balance in one payment (issue #55).
/// Marks the current period's existing unpaid transaction paid at the entered
/// amount when there is one; otherwise creates a new paid transaction dated
/// PaidDate. Always passes autoSyncTemplate: false to the shared mark-paid
/// path — a payoff figure is a one-time settlement, not a new recurring
/// PlannedAmount — but the completion check inside that shared path still
/// runs regardless, so EndDate is never touched and the plan deactivates the
/// same way no matter which path crossed the threshold.
/// </summary>

/// <summary>
/// Mirrors Go's UpdateFixedExpense: after the template itself is replaced,
/// reconciles the active period's transaction — spawns one if the edit made
/// the expense newly due, deletes the unpaid one if it's no longer due, or
/// propagates the edit onto the existing transaction (a narrower set of
/// fields if it's already paid). WEEK-unit expenses skip reconciliation
/// entirely: a period can hold several of their occurrences, so there's no
/// single "the current period's transaction" to reconcile.
///
/// Completes its own deferred HOOK (B5 batch 7): after a successful sync
/// onto the paid or still-unpaid branch, re-scores any pending
/// TransactionReview against that reconciled transaction — not run on the
/// spawn branch, since a brand-new transaction has no prior review to refresh.
/// </summary>
