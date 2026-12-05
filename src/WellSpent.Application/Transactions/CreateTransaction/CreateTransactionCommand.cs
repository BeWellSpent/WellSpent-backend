using MediatR;
using Microsoft.Extensions.Logging;
using WellSpent.Application.Budgets;
using WellSpent.Application.Common;
using WellSpent.Application.Notifications;
using WellSpent.Application.TransactionReviews;
using WellSpent.Application.TransferSuggestions;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Transactions.CreateTransaction;

/// <summary>
/// Mirrors Go's Create: a newly created Variable transaction (with a period)
/// is scored against active fixed expenses, queuing a review at >=80, and
/// other subscribed budget members are notified of the new transaction
/// (both via NotificationDispatcher).
/// </summary>
public sealed record CreateTransactionCommand(
    Guid UserId, string? Name, Money Amount, Money PlannedAmount, DateOnly? Date, DateOnly? RenewalDate,
    Guid? BudgetPeriodId, int? CategoryId, Guid? PaymentMethodId, string? TransactionFrequency, string? TransactionType,
    string? Flow = null)
    : IRequest<TransactionDto>;

public sealed class CreateTransactionCommandHandler(
    BudgetAccessGuard access, ITransactionRepository transactions, IBudgetProfileRepository profiles,
    IFixedExpenseRepository fixedExpenses, ITransactionReviewRepository reviews, IUserRepository users,
    NotificationDispatcher notifications, PaycheckPeriodTrigger paycheckTrigger, TransferSuggestionService transferSuggestions,
    ILogger<CreateTransactionCommandHandler> logger)
    : IRequestHandler<CreateTransactionCommand, TransactionDto>
{
    public async Task<TransactionDto> Handle(CreateTransactionCommand request, CancellationToken ct)
    {
        var transactionTypeId = TransactionTypeMapping.ToId(request.TransactionType);
        TransactionRules.AssertValidFlow(request.Flow);

        if (request.BudgetPeriodId is { } periodId)
        {
            await access.EnsureCollaboratorOfPeriodAsync(periodId, request.UserId, ct);
        }

        var created = await transactions.CreateTransactionAsync(new Transaction
        {
            Name = request.Name,
            Amount = request.Amount.ToDecimal(),
            PlannedAmount = request.PlannedAmount.ToDecimal(),
            Date = request.Date,
            RenewalDate = request.RenewalDate,
            BudgetPeriodId = request.BudgetPeriodId,
            CategoryId = TransactionRules.CategoryOrNull(request.CategoryId),
            PaymentMethodId = request.PaymentMethodId,
            TransactionFrequencyId = TransactionFrequencyMapping.ToId(request.TransactionFrequency),
            TransactionTypeId = transactionTypeId,
            Flow = request.Flow, // null: derived from the category and amount on save
        }, ct);

        if (transactionTypeId == 2 && request.BudgetPeriodId is { } createdPeriodId)
        {
            await ManualMatchReview.MaybeQueueReviewAsync(
                created, createdPeriodId, request.UserId, profiles, fixedExpenses, reviews, users, notifications, logger, ct);
            await notifications.HandleNewTransactionAsync(created, createdPeriodId, request.UserId, ct);
        }

        if (created.Flow == TransactionFlow.Income && request.BudgetPeriodId is { } incomePeriodId)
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

        if (created.Flow == TransactionFlow.Transfer && request.BudgetPeriodId is { } transferPeriodId)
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
}
