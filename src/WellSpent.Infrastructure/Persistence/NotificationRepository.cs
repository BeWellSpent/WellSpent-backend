using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Infrastructure.Persistence;

public sealed class NotificationRepository(NpgsqlDataSource dataSource) : INotificationRepository
{
    private const string ListSql =
        "select " + SqlColumns.Notification + " from notification where user_id = @userId " +
        "and (@budgetProfileId::uuid is null or budget_profile_id = @budgetProfileId) order by created_at desc limit @limit";
    private const string UnreadCountSql = "select count(*)::int from notification where user_id = @userId and not is_read";
    private const string MarkReadSql =
        "update notification set is_read = true where user_id = @userId and not is_read and (cardinality(@ids) = 0 or id = any(@ids))";
    private const string ListSubscriptionsSql =
        "select " + SqlColumns.AlertSubscription + " from alert_subscription where user_id = @userId and budget_profile_id = @budgetProfileId order by created_at";
    // Targets the unique index (user_id, budget_profile_id, alert_type, COALESCE(category_id, -1)).
    private const string UpsertSubscriptionSql =
        "insert into alert_subscription (user_id, budget_profile_id, alert_type, channel, threshold_pct, threshold_scope, category_id, notify_all_members) " +
        "values (@userId, @budgetProfileId, @alertType, @channel, @thresholdPct, @thresholdScope, @categoryId, @notifyAllMembers) " +
        "on conflict (user_id, budget_profile_id, alert_type, COALESCE(category_id, -1)) do update set " +
        "channel = excluded.channel, threshold_pct = excluded.threshold_pct, threshold_scope = excluded.threshold_scope, notify_all_members = excluded.notify_all_members " +
        "returning " + SqlColumns.AlertSubscription;
    private const string DeleteSubscriptionSql = "delete from alert_subscription where id = @id and user_id = @userId";
    private const string UpsertDeviceTokenSql =
        "insert into device_token (user_id, platform, token) values (@userId, @platform, @token) " +
        "on conflict (token) do update set user_id = excluded.user_id, platform = excluded.platform, updated_at = now() " +
        "returning " + SqlColumns.DeviceToken;
    private const string SubscribersSql =
        "select " + SqlColumns.AlertSubscription + " from alert_subscription where budget_profile_id = @budgetProfileId and alert_type = @alertType";
    private const string CreateSql =
        "insert into notification (user_id, budget_profile_id, alert_type, title, body) values (@userId, @budgetProfileId, @alertType, @title, coalesce(@body, '')) " +
        "returning " + SqlColumns.Notification;
    private const string DeviceTokensSql = "select " + SqlColumns.DeviceToken + " from device_token where user_id = @userId";

    public async Task<List<Notification>> ListAsync(Guid userId, Guid? budgetProfileId, int limit, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Notification>(ListSql, new { userId, budgetProfileId, limit })).AsList();
    }

    public async Task<int> GetUnreadCountAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<int>(UnreadCountSql, new { userId });
    }

    public async Task MarkReadAsync(Guid userId, List<Guid> ids, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(MarkReadSql, new { userId, ids = ids.ToArray() });
    }

    public async Task<List<AlertSubscription>> ListSubscriptionsAsync(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<AlertSubscription>(ListSubscriptionsSql, new { userId, budgetProfileId })).AsList();
    }

    public async Task<AlertSubscription> UpsertSubscriptionAsync(AlertSubscription subscription, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<AlertSubscription>(UpsertSubscriptionSql, new
        {
            userId = subscription.UserId, budgetProfileId = subscription.BudgetProfileId, alertType = subscription.AlertType,
            channel = subscription.Channel, thresholdPct = subscription.ThresholdPct, thresholdScope = subscription.ThresholdScope,
            categoryId = subscription.CategoryId, notifyAllMembers = subscription.NotifyAllMembers,
        });
    }

    // A no-op, not an error, when the row doesn't exist or isn't owned by this user.
    public async Task DeleteSubscriptionAsync(Guid id, Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(DeleteSubscriptionSql, new { id, userId });
    }

    public async Task<DeviceToken> UpsertDeviceTokenAsync(Guid userId, string platform, string token, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<DeviceToken>(UpsertDeviceTokenSql, new { userId, platform, token });
    }

    public async Task<List<AlertSubscription>> GetBudgetSubscribersAsync(Guid budgetProfileId, string alertType, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<AlertSubscription>(SubscribersSql, new { budgetProfileId, alertType })).AsList();
    }

    public async Task<Notification> CreateAsync(Notification notification, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<Notification>(CreateSql, new
        {
            userId = notification.UserId, budgetProfileId = notification.BudgetProfileId, alertType = notification.AlertType,
            title = notification.Title, body = notification.Body,
        });
    }

    public async Task<List<DeviceToken>> ListDeviceTokensForUserAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<DeviceToken>(DeviceTokensSql, new { userId })).AsList();
    }
}
