using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Configuration;
using WellSpent.Application.Plaid;
using WellSpent.Application.Plaid.DisconnectPlaid;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Tests.Plaid;

/// <summary>Mirrors internal/service/plaid_service_test.go's TestPlaid_Disconnect_* suite.</summary>
public sealed class DisconnectPlaidCommandHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IPlaidItemRepository _items = Substitute.For<IPlaidItemRepository>();
    private readonly IPlaidClient _plaid = Substitute.For<IPlaidClient>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();

    private DisconnectPlaidCommandHandler CreateHandler() => new(
        new PlaidAccessGuard(_users), _items,
        new PlaidItemRemoval(_plaid, _crypto, Options.Create(new AuthOptions { EncryptionKey = "test-key" }), NullLogger<PlaidItemRemoval>.Instance));

    private static User UsUser(string plan = "lifetime") => new() { Id = Guid.NewGuid(), Email = "u@example.com", CountryCode = "US", Plan = plan };

    [Fact]
    public async Task Success_MarksDisconnected()
    {
        var user = UsUser();
        var connId = Guid.NewGuid();
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _items.GetByIdAsync(connId, Arg.Any<CancellationToken>())
            .Returns(new PlaidItem { Id = connId, UserId = user.Id, AccessToken = "access-sandbox", ItemId = "item-1" });
        _crypto.Decrypt("access-sandbox", "test-key").Returns("decrypted");

        await CreateHandler().Handle(new DisconnectPlaidCommand(user.Id, connId), CancellationToken.None);

        await _items.Received(1).MarkDisconnectedAsync(connId, "user", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WrongUser_ThrowsForbiddenException()
    {
        var user = UsUser();
        var otherUserId = Guid.NewGuid();
        var connId = Guid.NewGuid();
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _items.GetByIdAsync(connId, Arg.Any<CancellationToken>())
            .Returns(new PlaidItem { Id = connId, UserId = otherUserId, AccessToken = "x", ItemId = "item-1" });

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            CreateHandler().Handle(new DisconnectPlaidCommand(user.Id, connId), CancellationToken.None));
    }

    [Fact]
    public async Task FreeTier_StillAllowed()
    {
        // Disconnect must never be gated by plan.
        var user = UsUser("free");
        var connId = Guid.NewGuid();
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _items.GetByIdAsync(connId, Arg.Any<CancellationToken>())
            .Returns(new PlaidItem { Id = connId, UserId = user.Id, AccessToken = "access-sandbox", ItemId = "item-1" });
        _crypto.Decrypt("access-sandbox", "test-key").Returns("decrypted");

        await CreateHandler().Handle(new DisconnectPlaidCommand(user.Id, connId), CancellationToken.None);

        await _items.Received(1).MarkDisconnectedAsync(connId, "user", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    private (User user, Guid connId) Arrange()
    {
        var user = UsUser();
        var connId = Guid.NewGuid();
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _items.GetByIdAsync(connId, Arg.Any<CancellationToken>())
            .Returns(new PlaidItem { Id = connId, UserId = user.Id, AccessToken = "access-sandbox", ItemId = "item-1" });
        _crypto.Decrypt("access-sandbox", "test-key").Returns("decrypted");
        return (user, connId);
    }

    [Fact]
    public async Task PlaidRefuses_ThrowsAndStaysConnected()
    {
        var (user, connId) = Arrange();
        _plaid.RemoveItemAsync("decrypted", Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new InvalidOperationException("plaid: item/remove: INTERNAL_SERVER_ERROR boom"));

        await Assert.ThrowsAsync<AppValidationException>(() =>
            CreateHandler().Handle(new DisconnectPlaidCommand(user.Id, connId), CancellationToken.None));

        await _items.DidNotReceive().MarkDisconnectedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("plaid: item/remove: ITEM_NOT_FOUND gone")]
    [InlineData("plaid: item/remove: INVALID_ACCESS_TOKEN bad")]
    public async Task AlreadyGoneAtPlaid_StillDisconnects(string message)
    {
        var (user, connId) = Arrange();
        _plaid.RemoveItemAsync("decrypted", Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new InvalidOperationException(message));

        await CreateHandler().Handle(new DisconnectPlaidCommand(user.Id, connId), CancellationToken.None);

        await _items.Received(1).MarkDisconnectedAsync(connId, "user", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }
}
