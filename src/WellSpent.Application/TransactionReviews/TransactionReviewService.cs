using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Application.Notifications;
using WellSpent.Application.TransactionReviews;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.TransactionReviews;

public sealed class TransactionReviewService(
    BudgetAccessGuard access,
    ITransactionReviewRepository reviews,
    ITransactionRepository transactions,
    IFixedExpenseRepository fixedExpenses,
    IBudgetProfileRepository profiles,
    ILogger<TransactionReviewService> logger,
    NotificationDispatcher notifications)
{
    /// <summary>
    /// Access is member-only (EnsureMemberOfPeriodAsync), not collaborator-or-
    /// above — mirrors a real Go permissiveness quirk: Go's ConfirmTransactionReview
    /// resolves the caller's role via getUserRoleForPeriod but discards it,
    /// checking only that the caller is a member. A Viewer can confirm a review.
    /// Mirrored as-is, not tightened here. The request's own budgetProfileId is
    /// also unused by Go beyond request shape — the profile actually acted on is
    /// always the one resolved from the review's real period, never what the
    /// caller claims.
    /// </summary>
    public async Task ConfirmTransactionReview(Guid userId, Guid reviewId, CancellationToken ct)
    {
        var review = await reviews.GetByIdAsync(reviewId, ct);
        var period = await access.EnsureMemberOfPeriodAsync(review.BudgetPeriodId, userId, ct);

        await TransactionReviewConfirmation.ConfirmTransactionMatchAsync(
            transactions, fixedExpenses, reviews, profiles, review, period.BudgetProfileId, logger, ct);
    }

    public async Task DismissTransactionReview(Guid userId, Guid reviewId, CancellationToken ct)
    {
        var review = await reviews.GetByIdAsync(reviewId, ct);
        await access.EnsureMemberOfPeriodAsync(review.BudgetPeriodId, userId, ct);
        await reviews.UpdateStatusAsync(review.Id, "dismissed", ct);
    }

    public async Task<List<TransactionReviewDto>> ListTransactionReviews(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureMemberForbiddenAsync(budgetProfileId, userId, ct);
        var rows = await reviews.ListAsync(budgetProfileId, ct);
        return rows.Select(TransactionReviewMapping.ToDto).ToList();
    }

    public async Task<TransactionReviewDto> MarkTransactionForReview(Guid userId, Guid transactionId, Guid matchedTransactionId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);

        var tx = await transactions.GetTransactionAsync(transactionId, ct);
        if (tx.TransactionTypeId != 2)
        {
            throw new AppValidationException("only variable transactions can be flagged for review");
        }
        if (tx.BudgetPeriodId is not { } periodId)
        {
            throw new AppValidationException("transaction has no budget period");
        }
        var period = await profiles.GetPeriodByIdAsync(periodId, ct);
        if (period.BudgetProfileId != budgetProfileId)
        {
            throw new ForbiddenException("transaction belongs to a different budget");
        }

        var matched = await transactions.GetTransactionAsync(matchedTransactionId, ct);
        if (matched.TransactionTypeId != 1)
        {
            throw new AppValidationException("can only match against a fixed transaction");
        }
        if (matched.BudgetPeriodId != periodId)
        {
            throw new ForbiddenException("matched transaction belongs to a different budget");
        }

        var review = await reviews.UpsertAsync(periodId, transactionId, matchedTransactionId, 100.0m, ct);

        await notifications.HandleReviewPendingAsync(budgetProfileId, tx.Name ?? "(unnamed)", ct);

        return TransactionReviewMapping.ToDto(review);
    }
}

/// <summary>Member-only — any role, matching Go's assertPeriodMember here (unlike ConfirmTransactionReview, which resolves the role via a different call but likewise never requires collaborator-or-above).</summary>

/// <summary>Mirrors Go's TransactionService.ListTransactionReviews — member-only, Forbidden-collapsing (never 404), matching TransactionService's own assertProfileMember rather than BudgetProfileService's.</summary>

/// <summary>
/// Flags a variable transaction as a likely duplicate of matchedTransactionId
/// — any Fixed-type transaction in the same period, whether spawned from a
/// FixedExpense template or a SavingsSource. Matching against the
/// transaction directly (rather than a FixedExpense template) means any
/// Fixed-type transaction can be a match target with no separate
/// savings-specific path. Access is checked against the caller-supplied
/// budgetProfileId first; only afterward do the subsequent checks verify the
/// transaction/matched transaction actually belong to it.
/// </summary>
