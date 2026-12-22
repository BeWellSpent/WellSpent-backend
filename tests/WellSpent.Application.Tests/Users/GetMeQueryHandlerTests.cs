using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Users;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using Xunit;

namespace WellSpent.Application.Tests.Users;

public sealed class GetMeQueryHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    [Fact]
    public async Task Handle_ReturnsMappedDto()
    {
        var user = new User
        {
            Id = Guid.NewGuid(), Email = "a@example.com", FirstName = "A", LastName = "B",
            IsActive = true, IsVerified = true, Language = "en", Currency = "USD",
            FilingStatus = "2", TaxPaymentFrequency = 3, Plan = "pro",
        };
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);

        var dto = await new UserService(_users, null!, null!, null!, null!, null!, null!, null!, null!, null!).GetMe(user.Id, CancellationToken.None);

        Assert.Equal(user.Id, dto.Id);
        Assert.Equal(2, dto.FilingStatus);
        Assert.Equal(3, dto.TaxPaymentFrequency);
        Assert.Equal("pro", dto.Plan);
        Assert.True(dto.IsVerified);
    }

    [Fact]
    public async Task Handle_TestAccount_ReportsVerifiedRegardlessOfStoredFlag()
    {
        var user = new User { Id = Guid.NewGuid(), Email = "qa@example.com", IsVerified = false, AccountType = "test" };
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);

        var dto = await new UserService(_users, null!, null!, null!, null!, null!, null!, null!, null!, null!).GetMe(user.Id, CancellationToken.None);

        Assert.True(dto.IsVerified);
    }

    [Fact]
    public async Task Handle_ApplePrivateRelayEmail_FlagsHasApplePrivateEmail()
    {
        var user = new User { Id = Guid.NewGuid(), Email = "abc123@privaterelay.appleid.com" };
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);

        var dto = await new UserService(_users, null!, null!, null!, null!, null!, null!, null!, null!, null!).GetMe(user.Id, CancellationToken.None);

        Assert.True(dto.HasApplePrivateEmail);
    }

    [Fact]
    public async Task AccountWithAPassword_ReportsIt_AndSkipsTheProviderLookup()
    {
        var user = new User { Id = Guid.NewGuid(), Email = "a@example.com", HashedPassword = "hash" };
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);

        var dto = await new UserService(_users, null!, null!, null!, null!, null!, null!, null!, null!, null!).GetMe(user.Id, CancellationToken.None);

        Assert.True(dto.HasPassword);
        Assert.Empty(dto.OauthProviders);
        await _users.DidNotReceive().ListOAuthAccountsByUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AccountWithoutAPassword_ListsItsLinkedProviders()
    {
        var user = new User { Id = Guid.NewGuid(), Email = "a@example.com", HashedPassword = null };
        _users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        _users.ListOAuthAccountsByUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(
        [
            new OAuthAccount { Id = Guid.NewGuid(), UserId = user.Id, OauthName = "google", AccountId = "g", AccountEmail = "a@example.com" },
            new OAuthAccount { Id = Guid.NewGuid(), UserId = user.Id, OauthName = "apple", AccountId = "a", AccountEmail = "a@example.com" },
        ]);

        var dto = await new UserService(_users, null!, null!, null!, null!, null!, null!, null!, null!, null!).GetMe(user.Id, CancellationToken.None);

        Assert.False(dto.HasPassword);
        Assert.Equal(["apple", "google"], dto.OauthProviders);
    }
}
