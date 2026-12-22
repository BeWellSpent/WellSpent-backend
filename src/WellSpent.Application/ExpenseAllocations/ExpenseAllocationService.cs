using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;

namespace WellSpent.Application.ExpenseAllocations;

public sealed class ExpenseAllocationService(
    BudgetAccessGuard access,
    IExpenseAllocationRepository allocations)
{
    public async Task DeleteExpenseAllocation(Guid userId, int id, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);
        await allocations.DeleteAsync(id, budgetProfileId, ct);
    }

    public async Task<List<ExpenseAllocationDto>> ListExpenseAllocations(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        var rows = await allocations.ListAsync(budgetProfileId, ct);
        return rows.Select(ExpenseAllocationMapping.ToDto).ToList();
    }

    /// <summary>BudgetPersonId null = unattributed, matching every other request body in this codebase (e.g. AddIncomeSourceCommand) — the 0-sentinel is a response-only convention, mirrored on ExpenseAllocationDto to match the wire exactly.</summary>
    public async Task<ExpenseAllocationDto> UpsertExpenseAllocation(Guid userId, Guid budgetProfileId, int categoryId, int? budgetPersonId, Money plannedAmount, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);
        await access.EnsureCategoryUsableAsync(categoryId, budgetProfileId, userId, ct);
        await access.EnsurePersonInBudgetAsync(budgetPersonId, budgetProfileId, ct);
        var allocation = await allocations.UpsertAsync(
            budgetProfileId, categoryId, budgetPersonId, plannedAmount.ToDecimal(), ct);
        return ExpenseAllocationMapping.ToDto(allocation);
    }
}

/// <summary>Mirrors Go's bare DELETE exactly: a no-op, not a 404, when id doesn't belong to budgetProfileId.</summary>
