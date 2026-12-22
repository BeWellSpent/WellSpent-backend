using WellSpent.Api.Auth;
using WellSpent.Application.Notifications;
using WellSpent.Api.Json;

namespace WellSpent.Api.Endpoints;

public static class NotificationEndpoints
{
    public static void MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/notifications").WithTags("notifications").RequireAuthorization();

        group.MapGet("", async (Guid? budgetProfileId, int? limit, HttpContext ctx, NotificationService notificationService, CancellationToken ct) =>
        {
            var result = await notificationService.ListNotifications(CurrentUser.GetId(ctx), budgetProfileId, limit ?? 0, ct);
            return Results.Ok(new NotificationsUnreadCountResponse(result.Notifications, result.UnreadCount));
        });

        group.MapPost("/mark-read", async (MarkReadRequestBody body, HttpContext ctx, NotificationService notificationService, CancellationToken ct) =>
        {
            await notificationService.MarkNotificationsRead(CurrentUser.GetId(ctx), body.Ids ?? [], ct);
            return Results.Ok();
        });

        group.MapGet("/unread-count", async (HttpContext ctx, NotificationService notificationService, CancellationToken ct) =>
        {
            var count = await notificationService.GetUnreadCount(CurrentUser.GetId(ctx), ct);
            return Results.Ok(new CountResponse(count));
        });

        group.MapGet("/alert-subscriptions", async (Guid budgetProfileId, HttpContext ctx, NotificationService notificationService, CancellationToken ct) =>
        {
            var subscriptions = await notificationService.ListAlertSubscriptions(CurrentUser.GetId(ctx), budgetProfileId, ct);
            return Results.Ok(new SubscriptionsResponse(subscriptions));
        });

        group.MapPut("/alert-subscriptions", async (UpsertSubscriptionRequestBody body, HttpContext ctx, NotificationService notificationService, CancellationToken ct) =>
        {
            var subscription = await notificationService.UpsertAlertSubscription(CurrentUser.GetId(ctx), body.BudgetProfileId, body.AlertType, body.Channel, body.ThresholdPct, body.ThresholdScope ?? "", body.CategoryId, body.NotifyAllMembers, ct);
            return Results.Ok(new SubscriptionResponse(subscription));
        });

        group.MapDelete("/alert-subscriptions/{id:guid}", async (Guid id, HttpContext ctx, NotificationService notificationService, CancellationToken ct) =>
        {
            await notificationService.DeleteAlertSubscription(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok();
        });

        group.MapPost("/device-tokens", async (RegisterDeviceTokenRequestBody body, HttpContext ctx, NotificationService notificationService, CancellationToken ct) =>
        {
            await notificationService.RegisterDeviceToken(CurrentUser.GetId(ctx), body.Token, body.Platform, ct);
            return Results.Ok();
        });
    }

    internal sealed record MarkReadRequestBody(List<Guid>? Ids);

    internal sealed record UpsertSubscriptionRequestBody(
        Guid BudgetProfileId, string AlertType, string Channel, decimal ThresholdPct,
        string? ThresholdScope, int? CategoryId, bool NotifyAllMembers);

    internal sealed record RegisterDeviceTokenRequestBody(string Token, string Platform);
}
