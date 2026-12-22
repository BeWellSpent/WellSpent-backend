using Microsoft.Extensions.Logging;
using WellSpent.Application.Budgets;
using WellSpent.Application.Common;
using WellSpent.Application.FixedExpenses;
using WellSpent.Application.Notifications;
using WellSpent.Application.TransactionReviews;
using WellSpent.Application.TransferSuggestions;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Transactions;

public sealed class TransactionService(
    BudgetAccessGuard access,
    ITransactionRepository transactions,
    IBudgetProfileRepository profiles,
    IFixedExpenseRepository fixedExpenses,
    ITransactionReviewRepository reviews,
    IUserRepository users,
    NotificationDispatcher notifications,
    PaycheckPeriodTrigger paycheckTrigger,
    TransferSuggestionService transferSuggestions,
    ILogger<TransactionService> logger)
{
    /// <summary>
    /// Mirrors Go's Create: a newly created Variable transaction (with a period)
    /// is scored against active fixed expenses, queuing a review at >=80, and
    /// other subscribed budget members are notified of the new transaction
    /// (both via NotificationDispatcher).
    /// </summary>
    public async Task<TransactionDto> CreateTransaction(Guid userId, string? name, Money amount, Money plannedAmount, DateOnly? date, DateOnly? renewalDate, Guid? budgetPeriodId, int? categoryId, Guid? paymentMethodId, string? transactionFrequency, string? transactionType, string? flow = null, CancellationToken ct = default)
    {
        var transactionTypeId = TransactionTypeMapping.ToId(transactionType);
        TransactionRules.AssertValidFlow(flow);

        // A transaction with no period belongs to no budget, so there is nothing to authorize it against (#161).
        if (budgetPeriodId is not { } periodId)
        {
            throw new AppValidationException("budgetPeriodId is required");
        }
        var targetPeriod = await access.EnsureCollaboratorOfPeriodAsync(periodId, userId, ct);
        await access.EnsureCategoryUsableAsync(categoryId, targetPeriod.BudgetProfileId, userId, ct);
        await access.EnsurePaymentMethodInBudgetAsync(paymentMethodId, targetPeriod.BudgetProfileId, ct);

        var created = await transactions.CreateTransactionAsync(new Transaction
        {
            Name = name,
            Amount = amount.ToDecimal(),
            PlannedAmount = plannedAmount.ToDecimal(),
            Date = date,
            RenewalDate = renewalDate,
            BudgetPeriodId = budgetPeriodId,
            CategoryId = TransactionRules.CategoryOrNull(categoryId),
            PaymentMethodId = paymentMethodId,
            TransactionFrequencyId = TransactionFrequencyMapping.ToId(transactionFrequency),
            TransactionTypeId = transactionTypeId,
            Flow = flow, // null: derived from the category and amount on save
        }, ct);

        if (transactionTypeId == 2 && budgetPeriodId is { } createdPeriodId)
        {
            await ManualMatchReview.MaybeQueueReviewAsync(
                created, createdPeriodId, userId, profiles, fixedExpenses, reviews, users, notifications, logger, ct);
            await notifications.HandleNewTransactionAsync(created, createdPeriodId, userId, ct);
        }

        if (created.Flow == TransactionFlow.Income && budgetPeriodId is { } incomePeriodId)
        {
            // A paycheck entered by hand closes an open paydays period exactly like one imported from the bank.
            try
            {
                var period = await profiles.GetPeriodByIdAsync(incomePeriodId, ct);
                await paycheckTrigger.TryApplyAsync(period.BudgetProfileId, created, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "transaction.paycheck_trigger_failed tx_id={TxId} period_id={PeriodId}", created.Id, incomePeriodId);
            }
        }

        if (created.Flow == TransactionFlow.Transfer && budgetPeriodId is { } transferPeriodId)
        {
            // A transfer typed by hand may complete a pair; the answer is still the user's, so nobody is notified.
            try
            {
                var period = await profiles.GetPeriodByIdAsync(transferPeriodId, ct);
                await transferSuggestions.DetectAsync(period.BudgetProfileId, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "transfer_suggestions.detect_failed tx_id={TxId} period_id={PeriodId}", created.Id, transferPeriodId);
            }
        }

        return TransactionMapping.ToDto(created);
    }

    public async Task DeleteTransaction(Guid userId, Guid id, CancellationToken ct)
    {
        var tx = await transactions.GetTransactionAsync(id, ct);
        if (tx.BudgetPeriodId is not { } periodId)
        {
            throw new ForbiddenException("access denied");
        }
        await access.EnsureCollaboratorOfPeriodAsync(periodId, userId, ct);

        // Synced bank data is hard to recover once deleted — block entirely, same as edits.
        if (tx.PlaidTransactionId is not null)
        {
            throw new AppValidationException("Plaid-imported transactions cannot be deleted");
        }

        // A bank import matched to this transaction would stay excluded and count nowhere once the cascade removes its review.
        var restored = await transactions.RestoreExcludedImportsMatchedToAsync([id], ct);
        if (restored > 0)
        {
            logger.LogInformation("transaction.delete_restored_imports transaction_id={TransactionId} restored={Restored}", id, restored);
        }

        await transactions.DeleteTransactionAsync(id, tx.BudgetPeriodId, ct);
    }

    public async Task<List<TransactionDto>> ListTransactions(Guid userId, Guid budgetPeriodId, int? categoryId, string? transactionType, bool focusedView, CancellationToken ct)
    {
        var period = await access.EnsureMemberOfPeriodAsync(budgetPeriodId, userId, ct);

        int? focusedPersonId = null;
        if (focusedView)
        {
            BudgetPerson person;
            try
            {
                person = await profiles.GetPersonByUserIdAsync(period.BudgetProfileId, userId, ct);
            }
            catch (NotFoundException)
            {
                throw new ForbiddenException("access denied");
            }
            focusedPersonId = person.Id;
        }

        var rows = await transactions.ListTransactionsAsync(
            budgetPeriodId, categoryId, TransactionTypeMapping.ToId(transactionType), focusedPersonId, ct);
        return rows.Select(TransactionMapping.ToDto).ToList();
    }

    /// <summary>
    /// Mirrors Go's MarkTransactionAsPaid, delegating the template-sync side
    /// effect to FixedExpensePaymentSync.MarkPaidAsync — the same shared path
    /// ConfirmTransactionReview and CreateFixedExpenseFromTransaction use (B5
    /// batch 7).
    /// </summary>
    public async Task<TransactionDto> MarkTransactionAsPaid(Guid userId, Guid id, Guid budgetPeriodId, Money paidAmount, DateOnly paidDate, CancellationToken ct)
    {
        var period = await access.EnsureCollaboratorOfPeriodAsync(budgetPeriodId, userId, ct);

        var autoSync = await FixedExpensePaymentSync.AutoUpdatePlannedAmountForAsync(profiles, period.BudgetProfileId, ct);
        var tx = await FixedExpensePaymentSync.MarkPaidAsync(
            transactions, fixedExpenses, id, budgetPeriodId, paidAmount.ToDecimal(), paidDate,
            autoSync, logger, ct);

        return TransactionMapping.ToDto(tx);
    }

    public async Task<TransactionDto> SetTransactionExcluded(Guid userId, Guid id, Guid budgetPeriodId, bool excluded, CancellationToken ct)
    {
        await access.EnsureCollaboratorOfPeriodAsync(budgetPeriodId, userId, ct);
        var tx = await transactions.SetTransactionExcludedAsync(id, budgetPeriodId, excluded, ct);
        return TransactionMapping.ToDto(tx);
    }

    public async Task<TransactionDto> SetTransactionPeriod(Guid userId, Guid id, Guid budgetPeriodId, Guid newBudgetPeriodId, CancellationToken ct)
    {
        await access.EnsureCollaboratorOfPeriodAsync(budgetPeriodId, userId, ct);
        // Also validates NewBudgetPeriodId exists (NotFoundException -> 404) and that the caller has access to it.
        var newPeriod = await access.EnsureCollaboratorOfPeriodAsync(newBudgetPeriodId, userId, ct);
        var tx = await transactions.SetTransactionPeriodOverrideAsync(id, budgetPeriodId, newPeriod.Id, ct);
        return TransactionMapping.ToDto(tx);
    }

    /// <summary>
    /// Undoes every *confirmed* TransactionReview against this transaction —
    /// drops the fixed-expense alias, un-excludes the imported variable
    /// transaction, and dismisses each such review — not just one. Dismissed,
    /// not reset to pending: the user just told us this specific match was
    /// wrong (or at least not final), so it must not immediately resurface as
    /// a new suggestion in the Review tab — a plain "Dismiss" has the exact
    /// same no-other-side-effects status transition, this just also runs the
    /// alias/exclusion cleanup a real dismiss doesn't need to. Every step here
    /// is best-effort/logged-and-continued, so a failure never un-does the
    /// unmark itself.
    /// </summary>
    public async Task<TransactionDto> UnmarkTransactionAsPaid(Guid userId, Guid id, Guid budgetPeriodId, CancellationToken ct)
    {
        await access.EnsureCollaboratorOfPeriodAsync(budgetPeriodId, userId, ct);
        var tx = await transactions.UnmarkTransactionAsPaidAsync(id, budgetPeriodId, ct);

        List<Domain.Entities.TransactionReview> matchedReviews;
        try
        {
            matchedReviews = await reviews.ListByMatchedTransactionIdAsync(tx.Id, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "transaction.unmark_paid: list reviews for transaction {TransactionId}", tx.Id);
            matchedReviews = [];
        }

        var anyConfirmed = false;
        foreach (var review in matchedReviews)
        {
            if (review.Status != "confirmed") continue;
            anyConfirmed = true;

            if (tx.FixedExpenseId is { } feId)
            {
                try
                {
                    var importedTx = await transactions.GetTransactionAsync(review.TransactionId, ct);
                    if (importedTx.Name is { } name)
                    {
                        await reviews.DeleteAliasAsync(feId, name, ct);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "transaction.unmark_paid: drop alias for fixed expense {FixedExpenseId}", feId);
                }
            }

            try
            {
                await transactions.SetTransactionExcludedAsync(review.TransactionId, review.BudgetPeriodId, false, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "transaction.unmark_paid: un-exclude imported transaction {TransactionId}", review.TransactionId);
            }
        }

        if (anyConfirmed)
        {
            try
            {
                await reviews.DismissConfirmedByMatchedTransactionAsync(tx.Id, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "transaction.unmark_paid: dismiss reviews for transaction {TransactionId}", tx.Id);
            }
        }

        return TransactionMapping.ToDto(tx);
    }

    /// <summary>
    /// A full edit, except for a Plaid-imported row, where only CategoryId and Flow may change.
    /// once the period has archived, and for any Plaid-imported row at any time.
    /// Deliberately does NOT call EnsureCollaboratorOfPeriodAsync (which would
    /// hard-block an archived period outright) — it does the role check directly
    /// so the archived case can still go through the category-only path. If the
    /// transaction has no BudgetPeriodId at all it is refused (#161); Go skipped every check.
    ///
    /// Completes batch 4's own deferred manual-match HOOK (B5 batch 7): editing
    /// a Variable transaction re-scores it against active fixed expenses, which
    /// can both queue a new review and remove a now-stale pending one.
    /// </summary>
    public async Task<TransactionDto> UpdateTransaction(Guid userId, Guid id, string? name, Money amount, Money plannedAmount, DateOnly? date, int? categoryId, Guid? paymentMethodId, string? transactionFrequency, string? transactionType, string? flow = null, CancellationToken ct = default)
    {
        var existing = await transactions.GetTransactionAsync(id, ct);
        var transactionTypeId = TransactionTypeMapping.ToId(transactionType);
        TransactionRules.AssertValidFlow(flow);

        var edit = new Transaction
        {
            Id = id,
            Name = name,
            Amount = amount.ToDecimal(),
            PlannedAmount = plannedAmount.ToDecimal(),
            Date = date,
            CategoryId = TransactionRules.CategoryOrNull(categoryId),
            PaymentMethodId = paymentMethodId,
            TransactionFrequencyId = TransactionFrequencyMapping.ToId(transactionFrequency),
            TransactionTypeId = transactionTypeId,
            Flow = flow, // null: re-derived on save if the category or sign changed
        };

        // No period means no budget to authorize against (#161).
        if (existing.BudgetPeriodId is not { } periodId)
        {
            throw new ForbiddenException("access denied");
        }

        var (period, role) = await access.GetPeriodRoleAsync(periodId, userId, ct);
        if (role != "admin" && role != "collaborator")
        {
            throw new ForbiddenException("access denied");
        }
        await access.EnsureCategoryUsableAsync(categoryId, period.BudgetProfileId, userId, ct);
        await access.EnsurePaymentMethodInBudgetAsync(paymentMethodId, period.BudgetProfileId, ct);
        // A bank-imported row keeps what the bank said; only its category and flow are the user's.
        if (existing.PlaidTransactionId is not null)
        {
            TransactionRules.AssertOnlyCategoryChanged(edit, existing);
        }

        var updated = await transactions.UpdateTransactionAsync(edit, ct);

        if (transactionTypeId == 2 && updated.BudgetPeriodId is { } updatedPeriodId)
        {
            await ManualMatchReview.MaybeQueueReviewAsync(
                updated, updatedPeriodId, userId, profiles, fixedExpenses, reviews, users, notifications, logger, ct);
        }

        return TransactionMapping.ToDto(updated);
    }
}
