using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Infrastructure.Persistence;

public sealed class PlaidItemRepository(NpgsqlDataSource dataSource) : IPlaidItemRepository
{
    private const string Cols = SqlColumns.PlaidItem;
    private const string CreateSql =
        "insert into plaid_item (user_id, budget_profile_id, access_token, item_id, institution_id, institution_name, status, cursor, last_synced_at) " +
        "values (@userId, @budgetProfileId, @accessToken, @itemId, @institutionId, @institutionName, @status, @cursor, @lastSyncedAt) returning " + Cols;
    private const string ByIdSql = "select " + Cols + " from plaid_item where id = @id";
    private const string ByItemIdSql = "select " + Cols + " from plaid_item where item_id = @itemId";
    private const string ByUserSql = "select " + Cols + " from plaid_item where user_id = @userId order by created_at desc";
    private const string NonDisconnectedSql = "select " + Cols + " from plaid_item where status <> 'disconnected'";

    private const string WithOwnerSql =
        "select " + Cols + ", owner_name as OwnerName, owner_plan as OwnerPlan, owner_last_active_at as OwnerLastActiveAt " +
        "from plaid_item_with_owner pi " +
        "where pi.budget_profile_id = @profileId and (pi.status <> 'disconnected' or (@recentSince::timestamptz is not null " +
        "and pi.disconnect_reason = 'inactivity' and pi.disconnected_at >= @recentSince " +
        "and not exists (select 1 from plaid_item newer where newer.budget_profile_id = pi.budget_profile_id and newer.user_id = pi.user_id " +
        "and newer.institution_id = pi.institution_id and newer.created_at > pi.created_at))) " +
        "order by pi.owner_name, pi.created_at desc";
    private const string AccountsByProfileSql =
        "select pm.plaid_item_id as PlaidItemId, pm.id as PaymentMethodId, pm.name as Name " +
        "from payment_methods pm join plaid_item pi on pi.id = pm.plaid_item_id " +
        "where pi.budget_profile_id = @profileId and pi.status <> 'disconnected' and pm.is_active order by pm.name, pm.id";
    // plaid_item_id on transaction is null for older rows, so the link goes through the payment method.
    private const string HistoryStartByProfileSql =
        "select pm.plaid_item_id as PlaidItemId, min(t.date) as EarliestDate " +
        "from transaction t join payment_methods pm on pm.id = t.payment_method_id join plaid_item pi on pi.id = pm.plaid_item_id " +
        "where pi.budget_profile_id = @profileId and pi.status <> 'disconnected' and t.plaid_transaction_id is not null group by pm.plaid_item_id";
    private const string UsersByIdSql = "select " + SqlColumns.User + " from users where id = any(@ids)";
    private const string SetInactivitySql = "update plaid_item set inactivity_notice_stage = @stage, inactivity_notice_at = @at where id = @id";
    private const string MarkDisconnectedSql =
        "update plaid_item set status = 'disconnected', disconnect_reason = @reason, disconnected_at = @at where id = @id";
    private const string UnsyncableSql =
        "select pi.budget_profile_id as BudgetProfileId, bp.name as BudgetName, owner.id as MemberUserId, " +
        "case when length(trim(coalesce(owner.first_name, '') || ' ' || coalesce(owner.last_name, ''))) > 0 " +
        "then trim(coalesce(owner.first_name, '') || ' ' || coalesce(owner.last_name, '')) else owner.email end as MemberName, " +
        "count(*)::int as ConnectionCount " +
        "from plaid_item pi join budget_profile bp on bp.id = pi.budget_profile_id join users owner on owner.id = pi.user_id " +
        "where owner.plan = 'free' and pi.status <> 'disconnected' and (bp.user_id = @userId or exists " +
        "(select 1 from budget_to_profile_mapping m where m.budget_profile_id = bp.id and m.user_id = @userId and m.is_active)) " +
        "group by pi.budget_profile_id, bp.name, owner.id, owner.first_name, owner.last_name, owner.email order by bp.name, MemberName";
    // Disconnected is final: a late sync failure or error webhook must not bring the link back as "error".
    private const string UpdateStatusSql =
        "update plaid_item set status = case when status = 'disconnected' and @status <> 'disconnected' then status else @status end " +
        "where id = @id returning " + Cols;
    private const string ResetCursorSql =
        "update plaid_item set cursor = null, last_synced_at = null, last_manual_resync_at = now(), status = 'active' where id = @id returning " + Cols;
    private const string ActiveForSyncSql =
        "select " + Cols + " from plaid_item pi where (status = 'active' or status = 'error') " +
        "and (last_synced_at is null or last_synced_at < now() - interval '1 day') " +
        "and exists (select 1 from budget_period bp where bp.budget_profile_id = pi.budget_profile_id and not bp.is_archived) " +
        "order by budget_profile_id, last_synced_at";
    private const string ActiveForProfileSql =
        "select " + Cols + " from plaid_item pi where budget_profile_id = @profileId and (status = 'active' or status = 'error') " +
        "and exists (select 1 from budget_period bp where bp.budget_profile_id = pi.budget_profile_id and not bp.is_archived) " +
        "order by last_synced_at";
    private const string UpdateSyncSql =
        "update plaid_item set cursor = @cursor, last_synced_at = now(), status = 'active' where id = @id returning " + Cols;

    internal sealed class OwnerRow : PlaidItemRow
    {
        public string OwnerName { get; set; } = "";
        public string OwnerPlan { get; set; } = "";
        public DateTime? OwnerLastActiveAt { get; set; }

        public PlaidItemWithOwnerRow ToOwnerRow() => new(ToEntity(), OwnerName, OwnerPlan, UtcTime.Offset(OwnerLastActiveAt));
    }

    internal sealed class AccountRow
    {
        public Guid PlaidItemId { get; set; }
        public Guid PaymentMethodId { get; set; }
        public string Name { get; set; } = "";
    }

    internal sealed class HistoryRow
    {
        public Guid PlaidItemId { get; set; }
        public DateOnly EarliestDate { get; set; }
    }

    internal sealed class UnsyncableRow
    {
        public Guid BudgetProfileId { get; set; }
        public string BudgetName { get; set; } = "";
        public Guid MemberUserId { get; set; }
        public string MemberName { get; set; } = "";
        public int ConnectionCount { get; set; }
    }

    public async Task<PlaidItem> CreateAsync(PlaidItem item, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleAsync<PlaidItemRow>(CreateSql, new
        {
            userId = item.UserId, budgetProfileId = item.BudgetProfileId, accessToken = item.AccessToken, itemId = item.ItemId,
            institutionId = item.InstitutionId, institutionName = item.InstitutionName, status = item.Status,
            cursor = item.Cursor, lastSyncedAt = item.LastSyncedAt,
        });
        return row.ToEntity();
    }

    public async Task<PlaidItem> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<PlaidItemRow>(ByIdSql, new { id }))?.ToEntity() ?? throw new NotFoundException("plaid_item", id.ToString());
    }

    public async Task<PlaidItem?> GetByItemIdAsync(string itemId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<PlaidItemRow>(ByItemIdSql, new { itemId }))?.ToEntity();
    }

    public async Task<List<PlaidItem>> ListByUserIdAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<PlaidItemRow>(ByUserSql, new { userId })).Select(r => r.ToEntity()).ToList();
    }

    public async Task<List<PlaidItem>> ListNonDisconnectedAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<PlaidItemRow>(NonDisconnectedSql)).Select(r => r.ToEntity()).ToList();
    }

    public async Task<List<PlaidItemWithOwnerRow>> ListActiveWithOwnerByBudgetProfileAsync(Guid profileId, CancellationToken ct, DateTimeOffset? recentSince = null)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<OwnerRow>(WithOwnerSql, new { profileId, recentSince });
        return rows.Select(r => r.ToOwnerRow()).ToList();
    }

    public async Task<List<PlaidItemAccountRow>> ListAccountsByBudgetProfileAsync(Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<AccountRow>(AccountsByProfileSql, new { profileId }))
            .Select(r => new PlaidItemAccountRow(r.PlaidItemId, r.PaymentMethodId, r.Name)).ToList();
    }

    public async Task<List<PlaidItemHistoryRow>> ListHistoryStartByBudgetProfileAsync(Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<HistoryRow>(HistoryStartByProfileSql, new { profileId }))
            .Select(r => new PlaidItemHistoryRow(r.PlaidItemId, r.EarliestDate)).ToList();
    }

    public async Task<List<InactivityCandidateRow>> ListForInactivityCheckAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var items = (await conn.QueryAsync<PlaidItemRow>(NonDisconnectedSql)).Select(r => r.ToEntity()).ToList();
        if (items.Count == 0)
        {
            return [];
        }
        var owners = (await conn.QueryAsync<UserRow>(UsersByIdSql, new { ids = items.Select(i => i.UserId).Distinct().ToArray() })).Select(r => r.ToEntity()).ToDictionary(u => u.Id);
        return items.Where(i => owners.ContainsKey(i.UserId)).Select(i => new InactivityCandidateRow(i, owners[i.UserId])).ToList();
    }

    public async Task SetInactivityNoticeAsync(Guid id, int stage, DateTimeOffset? at, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(SetInactivitySql, new { id, stage, at });
    }

    public async Task MarkDisconnectedAsync(Guid id, string reason, DateTimeOffset at, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(MarkDisconnectedSql, new { id, reason, at });
    }

    public async Task<List<UnsyncableConnectionRow>> ListUnsyncableForUserAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<UnsyncableRow>(UnsyncableSql, new { userId });
        return rows.Select(r => new UnsyncableConnectionRow(r.BudgetProfileId, r.BudgetName, r.MemberUserId, r.MemberName, r.ConnectionCount)).ToList();
    }

    public async Task<PlaidItem> UpdateStatusAsync(Guid id, string status, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<PlaidItemRow>(UpdateStatusSql, new { id, status }))?.ToEntity() ?? throw new NotFoundException("plaid_item", id.ToString());
    }

    public async Task<PlaidItem> ResetCursorAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<PlaidItemRow>(ResetCursorSql, new { id }))?.ToEntity() ?? throw new NotFoundException("plaid_item", id.ToString());
    }

    public async Task<List<PlaidItem>> ListActiveForSyncAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<PlaidItemRow>(ActiveForSyncSql)).Select(r => r.ToEntity()).ToList();
    }

    public async Task<List<PlaidItem>> ListActiveForProfileSyncAsync(Guid profileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<PlaidItemRow>(ActiveForProfileSql, new { profileId })).Select(r => r.ToEntity()).ToList();
    }

    public async Task<PlaidItem> UpdateSyncAsync(Guid id, string cursor, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<PlaidItemRow>(UpdateSyncSql, new { id, cursor }))?.ToEntity() ?? throw new NotFoundException("plaid_item", id.ToString());
    }
}
