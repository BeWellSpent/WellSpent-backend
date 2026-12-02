using MediatR;
using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Application.TransactionReviews;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.FixedExpenses.UpdateFixedExpense;

public sealed record UpdateFixedExpenseCommand(Guid UserId, Guid Id, Guid BudgetProfileId, FixedExpenseFields Fields)
    : IRequest<FixedExpenseDto>;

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
public sealed class UpdateFixedExpenseCommandHandler(
    BudgetAccessGuard access, IFixedExpenseRepository fixedExpenses, IBudgetProfileRepository profiles,
    ITransactionRepository transactions, ITransactionReviewRepository reviews, ILogger<UpdateFixedExpenseCommandHandler> logger)
    : IRequestHandler<UpdateFixedExpenseCommand, FixedExpenseDto>
{
    public async Task<FixedExpenseDto> Handle(UpdateFixedExpenseCommand request, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(request.BudgetProfileId, request.UserId, ct);

        var entity = FixedExpenseNormalization.BuildEntity(request.Fields);
        entity.Id = request.Id;
        entity.BudgetProfileId = request.BudgetProfileId;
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
            period = await profiles.GetLatestPeriodAsync(request.BudgetProfileId, ct);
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
                var ids = await fixedExpenses.ListUnpaidTransactionIdsAsync(fe.Id, request.BudgetProfileId, ct);
                await transactions.RestoreExcludedImportsMatchedToAsync(ids, ct);
                await fixedExpenses.DeleteUnpaidTransactionsAsync(fe.Id, request.BudgetProfileId, ct);
            }
            catch (Exception ex)
            {
                // A stale unpaid bill outlives the template change that should have replaced it.
                logger.LogError(ex, "fixed_expense.update_cleanup_failed fixed_expense_id={FixedExpenseId} profile_id={ProfileId}", fe.Id, request.BudgetProfileId);
            }
            return FixedExpenseMapping.ToDto(fe, today, amountPaid);
        }

        // Asks whether the bill exists at all, not whether it is unpaid — the
        // narrower question made an already-paid bill look absent and spawned
        // a duplicate (issue #62).
        var existing = await fixedExpenses.GetTransactionAsync(fe.Id, request.BudgetProfileId, ct);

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
                    fe.Id, request.BudgetProfileId, fe.Name, fe.CategoryId, fe.PaymentMethodId, ct, fe.Flow);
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
                    fe.Id, request.BudgetProfileId, fe.Name, fe.PlannedAmount, fe.CategoryId, fe.PaymentMethodId, txDate, ct, fe.Flow);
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
}
