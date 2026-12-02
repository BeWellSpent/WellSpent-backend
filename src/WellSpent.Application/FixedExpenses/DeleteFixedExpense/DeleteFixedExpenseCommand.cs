using MediatR;
using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.FixedExpenses.DeleteFixedExpense;

public sealed record DeleteFixedExpenseCommand(Guid UserId, Guid Id, Guid BudgetProfileId) : IRequest;

public sealed class DeleteFixedExpenseCommandHandler(
    BudgetAccessGuard access, IFixedExpenseRepository fixedExpenses, ITransactionRepository transactions,
    ILogger<DeleteFixedExpenseCommandHandler> logger)
    : IRequestHandler<DeleteFixedExpenseCommand>
{
    public async Task Handle(DeleteFixedExpenseCommand request, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(request.BudgetProfileId, request.UserId, ct);

        var fe = await fixedExpenses.GetByIdAsync(request.Id, ct);
        if (fe.BudgetProfileId != request.BudgetProfileId)
        {
            throw new ForbiddenException("access denied");
        }

        // Only the open period's unpaid rows go; earlier periods keep theirs. Imports matched to a row that goes count again.
        try
        {
            var ids = await fixedExpenses.ListUnpaidTransactionIdsAsync(request.Id, request.BudgetProfileId, ct);
            var restored = await transactions.RestoreExcludedImportsMatchedToAsync(ids, ct);
            await fixedExpenses.DeleteUnpaidTransactionsAsync(request.Id, request.BudgetProfileId, ct);
            logger.LogInformation("fixed_expense.delete_cleaned fixed_expense_id={FixedExpenseId} profile_id={ProfileId} removed={Removed} restored_imports={Restored}",
                request.Id, request.BudgetProfileId, ids.Count, restored);
        }
        catch (Exception ex)
        {
            // A deactivated template's unpaid bill stays on the period.
            logger.LogError(ex, "fixed_expense.delete_cleanup_failed fixed_expense_id={FixedExpenseId} profile_id={ProfileId}", request.Id, request.BudgetProfileId);
        }

        await fixedExpenses.DeactivateAsync(request.Id, request.BudgetProfileId, ct);
    }
}
