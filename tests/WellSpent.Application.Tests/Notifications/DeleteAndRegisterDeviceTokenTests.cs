using NSubstitute;
using WellSpent.Application.Notifications;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Notifications;

public sealed class DeleteAlertSubscriptionCommandHandlerTests
{
    [Fact]
    public async Task PassesIdAndUserIdThrough()
    {
        var notifications = Substitute.For<INotificationRepository>();
        var userId = Guid.NewGuid();
        var subId = Guid.NewGuid();

        await new NotificationService(notifications, null!, null!).DeleteAlertSubscription(userId, subId, CancellationToken.None);

        await notifications.Received(1).DeleteSubscriptionAsync(subId, userId, Arg.Any<CancellationToken>());
    }
}

public sealed class RegisterDeviceTokenCommandHandlerTests
{
    private readonly INotificationRepository _notifications = Substitute.For<INotificationRepository>();
    private NotificationService CreateHandler() => new(_notifications, null!, null!);

    [Fact]
    public async Task NonIosPlatform_Throws()
    {
        await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().RegisterDeviceToken(Guid.NewGuid(), "token-value", "android", CancellationToken.None));
    }

    [Fact]
    public async Task EmptyToken_Throws()
    {
        await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().RegisterDeviceToken(Guid.NewGuid(), "", "ios", CancellationToken.None));
    }

    [Fact]
    public async Task Success_Upserts()
    {
        var userId = Guid.NewGuid();

        await CreateHandler().RegisterDeviceToken(userId, "device-token", "ios", CancellationToken.None);

        await _notifications.Received(1).UpsertDeviceTokenAsync(userId, "ios", "device-token", Arg.Any<CancellationToken>());
    }
}
