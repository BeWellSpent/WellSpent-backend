using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Infrastructure.Persistence;

public sealed class ExpenseAllocationRepository(NpgsqlDataSource dataSource) : IExpenseAllocationRepository
{
    private const string ListSql = "select " + SqlColumns.ExpenseAllocation + " from expense_allocation where budget_profile_id = @budgetProfileId order by category_id, id";
    // Targets the unique index (budget_profile_id, category_id, COALESCE(budget_person_id, -1)).
    private const string UpsertSql =
        "insert into expense_allocation (budget_profile_id, category_id, budget_person_id, planned_amount) " +
        "values (@budgetProfileId, @categoryId, @budgetPersonId, @plannedAmount) " +
        "on conflict (budget_profile_id, category_id, COALESCE(budget_person_id, -1)) do update set planned_amount = excluded.planned_amount " +
        "returning " + SqlColumns.ExpenseAllocation;
    private const string DeleteSql = "delete from expense_allocation where id = @id and budget_profile_id = @budgetProfileId";

    public async Task<List<ExpenseAllocation>> ListAsync(Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<ExpenseAllocation>(ListSql, new { budgetProfileId })).AsList();
    }

    public async Task<ExpenseAllocation> UpsertAsync(
        Guid budgetProfileId, int categoryId, int? budgetPersonId, decimal plannedAmount, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<ExpenseAllocation>(UpsertSql, new { budgetProfileId, categoryId, budgetPersonId, plannedAmount });
    }

    // A no-op, not a 404, when nothing matches.
    public async Task DeleteAsync(int id, Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteSql, new { id, budgetProfileId });
    }
}
