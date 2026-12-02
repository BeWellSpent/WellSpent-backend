using MediatR;
using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Transactions.DeleteTransaction;

public sealed record DeleteTransactionCommand(Guid UserId, Guid Id) : IRequest;

public sealed class DeleteTransactionCommandHandler(
    BudgetAccessGuard access, ITransactionRepository transactions, ILogger<DeleteTransactionCommandHandler> logger)
    : IRequestHandler<DeleteTransactionCommand>
{
    public async Task Handle(DeleteTransactionCommand request, CancellationToken ct)
    {
        var tx = await transactions.GetTransactionAsync(request.Id, ct);
        if (tx.BudgetPeriodId is { } periodId)
        {
            await access.EnsureCollaboratorOfPeriodAsync(periodId, request.UserId, ct);
        }

        // Synced bank data is hard to recover once deleted — block entirely, same as edits.
        if (tx.PlaidTransactionId is not null)
        {
            throw new AppValidationException("Plaid-imported transactions cannot be deleted");
        }

        // A bank import matched to this transaction would stay excluded and count nowhere once the cascade removes its review.
        var restored = await transactions.RestoreExcludedImportsMatchedToAsync([request.Id], ct);
        if (restored > 0)
        {
            logger.LogInformation("transaction.delete_restored_imports transaction_id={TransactionId} restored={Restored}", request.Id, restored);
        }

        await transactions.DeleteTransactionAsync(request.Id, tx.BudgetPeriodId, ct);
    }
}
