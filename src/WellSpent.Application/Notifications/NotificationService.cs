using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Notifications;

public sealed class NotificationService(
    INotificationRepository notifications,
    IUserRepository users,
    BudgetAccessGuard access)
{
    public async Task DeleteAlertSubscription(Guid userId, Guid subscriptionId, CancellationToken ct)
    {
        await notifications.DeleteSubscriptionAsync(subscriptionId, userId, ct);
    }

    public Task<int> GetUnreadCount(Guid userId, CancellationToken ct) =>
        notifications.GetUnreadCountAsync(userId, ct);

    /// <summary>No membership check — scoped by (user_id, budget_profile_id) in the query itself, so a non-member just gets an empty list.</summary>
    public async Task<List<AlertSubscriptionDto>> ListAlertSubscriptions(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        var subs = await notifications.ListSubscriptionsAsync(userId, budgetProfileId, ct);
        return subs.ToDtos();
    }

    public async Task<ListNotificationsResult> ListNotifications(Guid userId, Guid? budgetProfileId, int rawLimit, CancellationToken ct)
    {
        var limit = rawLimit > 0 ? rawLimit : NotificationConstants.DefaultListLimit;
        var notifs = await notifications.ListAsync(userId, budgetProfileId, limit, ct);
        var unreadCount = await notifications.GetUnreadCountAsync(userId, ct);
        return new ListNotificationsResult(notifs.ToDtos(), unreadCount);
    }

    /// <summary>Empty Ids marks ALL of the user's unread notifications as read.</summary>
    public async Task MarkNotificationsRead(Guid userId, List<Guid> ids, CancellationToken ct)
    {
        await notifications.MarkReadAsync(userId, ids, ct);
    }

    public async Task RegisterDeviceToken(Guid userId, string token, string platform, CancellationToken ct)
    {
        if (platform != "ios")
        {
            throw new AppValidationException("platform must be \"ios\"");
        }
        if (string.IsNullOrEmpty(token))
        {
            throw new AppValidationException("token is required");
        }

        await notifications.UpsertDeviceTokenAsync(userId, platform, token, ct);
    }

    public async Task<AlertSubscriptionDto> UpsertAlertSubscription(Guid userId, Guid budgetProfileId, string alertType, string channel, decimal thresholdPct, string thresholdScope, int? categoryId, bool notifyAllMembers, CancellationToken ct)
    {
        // Caller must be a member of the budget. A non-member's
        // NotFoundException propagates as-is (404) — mirrors Go exactly;
        // this check, unlike Invite's admin checks, does not collapse to 403.
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        await access.EnsureCategoryUsableAsync(categoryId, budgetProfileId, userId, ct);

        // Free tier: new_transaction alerts and more than 2 subscriptions per budget require Pro.
        var caller = await users.GetByIdAsync(userId, ct);
        if (caller.Plan == "free")
        {
            if (alertType == NotificationConstants.AlertTypeNewTransaction)
            {
                throw new AppValidationException("free tier: new_transaction alerts require a Pro subscription");
            }
            var existing = await notifications.ListSubscriptionsAsync(userId, budgetProfileId, ct);
            if (existing.Count >= NotificationConstants.FreeTierMaxSubscriptionsPerBudget &&
                !existing.Any(s => s.AlertType == alertType))
            {
                throw new AppValidationException("free tier: budget alerts are limited to 2; upgrade to Pro for unlimited");
            }
        }

        var subscription = new AlertSubscription
        {
            UserId = userId,
            BudgetProfileId = budgetProfileId,
            AlertType = alertType,
            Channel = channel,
            ThresholdPct = alertType == NotificationConstants.AlertTypeSpendingThreshold ? thresholdPct : null,
            ThresholdScope = string.IsNullOrEmpty(thresholdScope) ? null : thresholdScope,
            CategoryId = categoryId,
            NotifyAllMembers = notifyAllMembers,
        };

        var saved = await notifications.UpsertSubscriptionAsync(subscription, ct);
        return saved.ToDto();
    }
}

public sealed record ListNotificationsResult(List<NotificationDto> Notifications, int UnreadCount);
