using WellSpent.Domain.Entities;

namespace WellSpent.Application.Notifications;

public static class NotificationMapping
{
    public static NotificationDto ToDto(this Notification n) =>
        new(n.Id, n.UserId, n.BudgetProfileId, n.AlertType, n.Title, n.Body, n.IsRead, n.CreatedAt);

    public static AlertSubscriptionDto ToDto(this AlertSubscription s) =>
        new(s.Id, s.UserId, s.BudgetProfileId, s.AlertType, s.Channel, s.ThresholdPct, s.ThresholdScope, s.CategoryId, s.NotifyAllMembers, s.CreatedAt);

    public static List<NotificationDto> ToDtos(this IEnumerable<Notification>? rows) => (rows ?? []).Select(ToDto).ToList();

    public static List<AlertSubscriptionDto> ToDtos(this IEnumerable<AlertSubscription>? rows) => (rows ?? []).Select(ToDto).ToList();
}
