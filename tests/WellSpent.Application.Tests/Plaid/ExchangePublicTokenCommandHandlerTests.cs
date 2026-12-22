using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Common;
using WellSpent.Application.Configuration;
using WellSpent.Application.Plaid;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Tests.Plaid;

/// <summary>Mirrors internal/service/plaid_service_test.go's TestPlaid_ExchangePublicToken_* suite.</summary>
public sealed class ExchangePublicTokenCommandHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly IPlaidItemRepository _items = Substitute.For<IPlaidItemRepository>();
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly IPlaidClient _plaid = Substitute.For<IPlaidClient>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();

    // Unconfigured CreateScope() returns null; PlaidItemSync catches and logs it.
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();

    private PlaidService CreateHandler() => new(new PlaidAccessGuard(_users), new BudgetAccessGuard(_profiles), _items, null!, _plaid, _crypto, Options.Create(new AuthOptions { EncryptionKey = "test-key" }), null!, new PlaidPaymentMethodSync(_profiles, _transactions, NullLogger<PlaidPaymentMethodSync>.Instance), new PlaidItemSync(_scopeFactory, NullLogger<PlaidItemSync>.Instance), NullLogger<PlaidService>.Instance, null!, null!);

    private static User UsUser(string plan = "lifetime") => new() { Id = Guid.NewGuid(), Email = "u@example.com", CountryCode = "US", Plan = plan };

    [Fact]
    public async Task Success_StoresItemForCallerAndProfile()
    {
        var user = UsUser();
        var profileId = Guid.NewGuid();
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = user.Id, Name = "x", Cycle = "monthly" });
        _plaid.ExchangePublicTokenAsync("public-token-sandbox", Arg.Any<CancellationToken>())
            .Returns(new PlaidExchangedToken("access-token", "item-id-123"));
        _crypto.Encrypt("access-token", "test-key").Returns("encrypted-access-token");
        _plaid.GetAccountsAsync("access-token", Arg.Any<CancellationToken>())
            .Returns(new PlaidAccountsResult([], ""));
        _items.CreateAsync(Arg.Any<PlaidItem>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                var item = (PlaidItem)info[0];
                item.Id = Guid.NewGuid();
                item.Status = "active";
                return Task.FromResult(item);
            });

        var result = await CreateHandler().ExchangePublicToken(user.Id, profileId, "public-token-sandbox", CancellationToken.None);

        Assert.Equal(profileId, result.BudgetProfileId);
        Assert.Equal("active", result.Status);
    }

    [Fact]
    public async Task FreeTier_ThrowsAppValidationException()
    {
        var user = UsUser("free");
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);

        await Assert.ThrowsAsync<AppValidationException>(() =>
            CreateHandler().ExchangePublicToken(user.Id, Guid.NewGuid(), "public-token-sandbox", CancellationToken.None));
    }

    private (User user, Guid profileId) ArrangeLinkOf(string institutionId, params PlaidItem[] existing)
    {
        var user = UsUser();
        var profileId = Guid.NewGuid();
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = user.Id, Name = "x", Cycle = "monthly" });
        _plaid.ExchangePublicTokenAsync("public", Arg.Any<CancellationToken>()).Returns(new PlaidExchangedToken("access-token", "new-item"));
        _crypto.Encrypt("access-token", "test-key").Returns("enc");
        _plaid.GetAccountsAsync("access-token", Arg.Any<CancellationToken>()).Returns(new PlaidAccountsResult([], institutionId));
        foreach (var e in existing) { e.BudgetProfileId = profileId; e.UserId = user.Id; }
        _items.ListByUserIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(existing.ToList());
        _items.CreateAsync(Arg.Any<PlaidItem>(), Arg.Any<CancellationToken>()).Returns(i => { var it = (PlaidItem)i[0]; it.Id = Guid.NewGuid(); it.Status = "active"; return Task.FromResult(it); });
        return (user, profileId);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("error")]
    public async Task InstitutionAlreadyLinked_RejectsAndRemovesNewItem(string status)
    {
        var (user, profileId) = ArrangeLinkOf("ins_1", new PlaidItem { AccessToken = "x", ItemId = "old", Id = Guid.NewGuid(), InstitutionId = "ins_1", Status = status });

        await Assert.ThrowsAsync<AppValidationException>(() =>
            CreateHandler().ExchangePublicToken(user.Id, profileId, "public", CancellationToken.None));

        await _plaid.Received(1).RemoveItemAsync("access-token", Arg.Any<CancellationToken>());
        await _items.DidNotReceive().CreateAsync(Arg.Any<PlaidItem>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DisconnectedOrOtherBank_IsAllowed()
    {
        var (user, profileId) = ArrangeLinkOf("ins_1",
            new PlaidItem { AccessToken = "x", ItemId = "old", Id = Guid.NewGuid(), InstitutionId = "ins_1", Status = "disconnected" },
            new PlaidItem { AccessToken = "x", ItemId = "old", Id = Guid.NewGuid(), InstitutionId = "ins_2", Status = "active" });

        await CreateHandler().ExchangePublicToken(user.Id, profileId, "public", CancellationToken.None);

        await _items.Received(1).CreateAsync(Arg.Any<PlaidItem>(), Arg.Any<CancellationToken>());
        await _plaid.DidNotReceive().RemoveItemAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Viewer_IsForbidden_AndTheTokenIsNeverExchanged()
    {
        var user = UsUser();
        var profileId = Guid.NewGuid();
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" });
        _profiles.GetPersonByUserIdAsync(profileId, user.Id, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 4, BudgetProfileId = profileId, UserId = user.Id, Role = "viewer" });

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateHandler().ExchangePublicToken(user.Id, profileId, "public-token", CancellationToken.None));

        await _plaid.DidNotReceiveWithAnyArgs().ExchangePublicTokenAsync(default!, default);
    }
}
