using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Categories;

public sealed class CategoryService(
    ITransactionRepository transactions)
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
    /// No membership check: categories are user-scoped (system + the caller's
    /// own), not budget-scoped. When BudgetProfileId is given, also includes
    /// categories referenced by that budget's transactions/fixed expenses, so a
    /// collaborator can see categories the owner created — matching Go exactly,
    /// including the absence of a membership check on that budget id.
    /// </summary>
    public async Task<List<CategoryDto>> ListCategories(Guid userId, Guid? budgetProfileId, CancellationToken ct)
    {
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
    /// System categories take a separate path (color only, no ownership check —
    /// there is none to make).
    /// </summary>
    public async Task<CategoryDto> UpdateCategory(Guid userId, int id, string name, string color, CancellationToken ct)
    {
        var existing = await transactions.GetCategoryAsync(id, ct);
        var updated = existing.IsSystem
            ? await transactions.UpdateSystemCategoryColorAsync(id, color, ct)
            : await transactions.UpdateCategoryAsync(id, userId, name, color, ct);
        return CategoryMapping.ToDto(updated);
    }
}
