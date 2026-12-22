using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Categories;

public sealed class CategoryService(
    ITransactionRepository transactions,
    BudgetAccessGuard access)
{
    public async Task<CategoryDto> CreateCategory(Guid userId, string name, string color, CancellationToken ct)
    {
        var category = await transactions.CreateCategoryAsync(name, userId, color, ct);
        return CategoryMapping.ToDto(category);
    }

    public async Task DeleteCategory(Guid userId, int id, int replacementId, CancellationToken ct)
    {
        var category = await transactions.GetCategoryAsync(id, ct);
        if (category.IsSystem)
        {
            throw new ForbiddenException("system categories cannot be deleted");
        }
        if (category.UserId != userId)
        {
            throw new ForbiddenException("access denied");
        }

        var replacement = await transactions.GetCategoryAsync(replacementId, ct);
        if (replacement.UserId is { } replacementOwnerId && replacementOwnerId != userId)
        {
            throw new ForbiddenException("replacement category is not accessible");
        }

        await transactions.DeleteCategoryAndReassignAsync(id, userId, replacementId, ct);
    }

    /// <summary>
    /// Categories are user-scoped (system + the caller's own). When BudgetProfileId is given, the caller must be on
    /// that budget (#161), and it also includes categories that budget's transactions and bills use, so a collaborator
    /// sees ones the owner created. A system category shows the caller's own colour.
    /// </summary>
    public async Task<List<CategoryDto>> ListCategories(Guid userId, Guid? budgetProfileId, CancellationToken ct)
    {
        if (budgetProfileId is { } memberOf)
        {
            await access.EnsureMemberForbiddenAsync(memberOf, userId, ct);
        }
        var rows = budgetProfileId is { } profileId
            ? await transactions.ListCategoriesForBudgetAsync(userId, profileId, ct)
            : await transactions.ListCategoriesAsync(userId, ct);
        return rows.Select(CategoryMapping.ToDto).ToList();
    }

    /// <summary>
    /// Mirrors a genuine Go quirk: updating a category owned by someone else
    /// returns NotFound (404), not Forbidden (403) — the repository's WHERE
    /// clause scopes by (id, userId, not-system) directly, so another user's
    /// category simply never matches rather than being explicitly rejected.
    /// A system category takes a separate path: only the caller's own colour for it is stored (#161).
    /// </summary>
    public async Task<CategoryDto> UpdateCategory(Guid userId, int id, string name, string color, CancellationToken ct)
    {
        var existing = await transactions.GetCategoryAsync(id, ct);
        var updated = existing.IsSystem
            ? await transactions.UpdateSystemCategoryColorAsync(id, userId, color, ct)
            : await transactions.UpdateCategoryAsync(id, userId, name, color, ct);
        return CategoryMapping.ToDto(updated);
    }
}
