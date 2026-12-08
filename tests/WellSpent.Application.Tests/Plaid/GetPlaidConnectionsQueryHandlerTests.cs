using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Common;
using WellSpent.Application.Plaid;
using WellSpent.Application.Plaid.GetPlaidConnections;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Tests.Plaid;

/// <summary>Mirrors internal/service/plaid_service_test.go's TestPlaid_GetConnections_ByBudget_* suite.</summary>
public sealed class GetPlaidConnectionsQueryHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly IPlaidItemRepository _items = Substitute.For<IPlaidItemRepository>();

    private GetPlaidConnectionsQueryHandler CreateHandler() => new(
        new PlaidAccessGuard(_users), new BudgetAccessGuard(_profiles), _items, _users,
        NullLogger<GetPlaidConnectionsQueryHandler>.Instance);

    private static User UsUser() => new() { Id = Guid.NewGuid(), Email = "u@example.com", CountryCode = "US", Plan = "lifetime" };

    [Fact]
    public async Task ByBudget_MarksOwnershipAndEntitlement()
    {
        var caller = UsUser();
        var profileId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();

        _users.GetByIdAsync(caller.Id, Arg.Any<CancellationToken>()).Returns(caller);
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = caller.Id, Name = "x", Cycle = "monthly" });
        _items.ListActiveWithOwnerByBudgetProfileAsync(profileId, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(
        [
            new PlaidItemWithOwnerRow(new PlaidItem { Id = Guid.NewGuid(), UserId = caller.Id, Status = "active", AccessToken = "x", ItemId = "i1" }, "Ada Lovelace", "lifetime"),
            new PlaidItemWithOwnerRow(new PlaidItem { Id = Guid.NewGuid(), UserId = otherUserId, Status = "active", AccessToken = "x", ItemId = "i2" }, "Grace Hopper", "free"),
        ]);
        _items.ListUnsyncableForUserAsync(caller.Id, Arg.Any<CancellationToken>()).Returns([]);

        var result = await CreateHandler().Handle(new GetPlaidConnectionsQuery(caller.Id, profileId), CancellationToken.None);

        Assert.Equal(2, result.Connections.Count);
        Assert.True(result.Connections[0].IsOwner);
        Assert.Equal("Ada Lovelace", result.Connections[0].OwnerName);
        Assert.True(result.Connections[0].SyncEnabled);

        // A co-member's connection: visible, not actionable, flagged as never syncing.
        Assert.False(result.Connections[1].IsOwner);
        Assert.Equal("Grace Hopper", result.Connections[1].OwnerName);
        Assert.False(result.Connections[1].SyncEnabled);
    }

    [Fact]
    public async Task ByBudget_NotAMember_ThrowsForbiddenException()
    {
        var caller = UsUser();
        var profileId = Guid.NewGuid();
        _users.GetByIdAsync(caller.Id, Arg.Any<CancellationToken>()).Returns(caller);
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" });
        _profiles.GetPersonByUserIdAsync(profileId, caller.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPerson>(new NotFoundException("budget_person", caller.Id.ToString())));

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            CreateHandler().Handle(new GetPlaidConnectionsQuery(caller.Id, profileId), CancellationToken.None));
    }

    [Fact]
    public async Task UserWide_LeavesOutDisconnectedLinks_KeepsBrokenOnes()
    {
        var caller = UsUser();
        _users.GetByIdAsync(caller.Id, Arg.Any<CancellationToken>()).Returns(caller);
        PlaidItem Item(string status) => new() { Id = Guid.NewGuid(), UserId = caller.Id, Status = status, AccessToken = "x", ItemId = status };
        _items.ListByUserIdAsync(caller.Id, Arg.Any<CancellationToken>()).Returns([Item("active"), Item("disconnected"), Item("error"), Item("disconnected")]);
        _items.ListUnsyncableForUserAsync(caller.Id, Arg.Any<CancellationToken>()).Returns([]);

        var result = await CreateHandler().Handle(new GetPlaidConnectionsQuery(caller.Id, null), CancellationToken.None);

        // An errored link still needs its owner's attention; a disconnected one is history, not a connection.
        Assert.Equal(["active", "error"], result.Connections.Select(c => c.Status).ToList());
    }

    [Fact]
    public async Task ByBudget_ShowsAPausedLink_AndARecentInactivityDisconnect()
    {
        var caller = UsUser();
        var profileId = Guid.NewGuid();
        var away = DateTimeOffset.UtcNow.AddDays(-40);
        _users.GetByIdAsync(caller.Id, Arg.Any<CancellationToken>()).Returns(caller);
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = caller.Id, Name = "x", Cycle = "monthly" });
        _items.ListActiveWithOwnerByBudgetProfileAsync(profileId, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(
        [
            new PlaidItemWithOwnerRow(new PlaidItem { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Status = "active", AccessToken = "x", ItemId = "i1" }, "Monica", "pro", away),
            new PlaidItemWithOwnerRow(new PlaidItem { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Status = "disconnected", DisconnectReason = "inactivity",
                DisconnectedAt = DateTimeOffset.UtcNow.AddDays(-2), AccessToken = "x", ItemId = "i2" }, "Sam", "pro", away),
        ]);
        _items.ListUnsyncableForUserAsync(caller.Id, Arg.Any<CancellationToken>()).Returns([]);

        var result = await CreateHandler().Handle(new GetPlaidConnectionsQuery(caller.Id, profileId), CancellationToken.None);

        Assert.True(result.Connections[0].PausedForInactivity);
        Assert.Equal(away, result.Connections[0].InactiveSince);
        Assert.False(result.Connections[1].PausedForInactivity);
        Assert.Equal("inactivity", result.Connections[1].DisconnectReason);
        await _items.Received(1).ListActiveWithOwnerByBudgetProfileAsync(profileId, Arg.Any<CancellationToken>(), Arg.Is<DateTimeOffset?>(d => d < DateTimeOffset.UtcNow.AddDays(-29)));
    }
}
