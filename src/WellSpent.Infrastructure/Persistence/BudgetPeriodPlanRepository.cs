using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Infrastructure.Persistence;

public sealed class BudgetPeriodPlanRepository(NpgsqlDataSource dataSource) : IBudgetPeriodPlanRepository
{
    private const string ListSql = "select " + SqlColumns.BudgetPeriodPlan + " from budget_period_plan where budget_period_id = any(@ids)";
    private const string ExistsSql = "select exists (select 1 from budget_period_plan where budget_period_id = @budgetPeriodId)";
    private const string AddSql =
        "insert into budget_period_plan (budget_period_id, category_id, budget_person_id, planned_amount) " +
        "select * from unnest(@periodIds::uuid[], @categoryIds::int[], @personIds::int[], @amounts::numeric[])";

    public async Task<List<BudgetPeriodPlan>> ListAsync(IReadOnlyCollection<Guid> budgetPeriodIds, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<BudgetPeriodPlan>(ListSql, new { ids = budgetPeriodIds.ToArray() })).AsList();
    }

    public async Task<bool> ExistsAsync(Guid budgetPeriodId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<bool>(ExistsSql, new { budgetPeriodId });
    }

    public async Task AddRangeAsync(IReadOnlyCollection<BudgetPeriodPlan> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return;
        }
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(AddSql, new
        {
            periodIds = rows.Select(r => r.BudgetPeriodId).ToArray(),
            categoryIds = rows.Select(r => r.CategoryId).ToArray(),
            personIds = rows.Select(r => r.BudgetPersonId).ToArray(),
            amounts = rows.Select(r => r.PlannedAmount).ToArray(),
        });
    }
}
