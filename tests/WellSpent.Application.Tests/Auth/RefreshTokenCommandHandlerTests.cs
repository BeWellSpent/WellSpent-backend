using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Auth;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Auth;

public sealed class RefreshTokenCommandHandlerTests
{
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();
    private readonly IJwtService _jwt = Substitute.For<IJwtService>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();

    private AuthService CreateHandler() =>
        new(_users, null!, null!, _jwt, _refreshTokens, null!, NullLogger<AuthService>.Instance, null!, null!, null!, null!, null!, null!, null!);

    private static WellSpent.Domain.Entities.RefreshToken Row(Guid userId, string deviceId, DateTime expiresAt, DateTime? revokedAt = null, int lifetimeSeconds = 86400) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        DeviceId = deviceId,
        TokenHash = "irrelevant",
        LifetimeSeconds = lifetimeSeconds,
        ExpiresAt = expiresAt,
        RevokedAt = revokedAt,
        SessionStartedAt = DateTime.UtcNow.AddDays(-1),
    };

    [Fact]
    public async Task Success_RotatesAndReturnsNewTokens()
    {
        var userId = Guid.NewGuid();
        var row = Row(userId, "device-1", DateTime.UtcNow.AddDays(1));
        _refreshTokens.GetByHashAsync(RefreshTokenGenerator.Hash("raw-token"), Arg.Any<CancellationToken>()).Returns(row);
        _users.GetByIdAsync(userId, Arg.Any<CancellationToken>()).Returns(new WellSpent.Domain.Entities.User { Id = userId, Email = "u@example.com" });
        _jwt.GenerateToken(userId, AuthConstants.AccessTokenLifetime).Returns("new-access-token");

        var result = await CreateHandler().RefreshToken("raw-token", "device-1", CancellationToken.None);

        Assert.Equal("new-access-token", result.AccessToken);
        Assert.Equal((long)AuthConstants.AccessTokenLifetime.TotalSeconds, result.ExpiresIn);
        Assert.False(string.IsNullOrEmpty(result.RefreshToken));
        await _refreshTokens.Received(1).RevokeAsync(row.Id, Arg.Any<CancellationToken>());
        await _refreshTokens.Received(1).IssueAsync(userId, "device-1", Arg.Any<string>(), row.LifetimeSeconds, Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), row.SessionStartedAt);
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _users.Received(1).RecordActivityAsync(userId, Arg.Any<DateTimeOffset>(), UserActivity.Throttle, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ActivityWriteFailing_DoesNotFailTheRefresh()
    {
        var userId = Guid.NewGuid();
        _refreshTokens.GetByHashAsync(RefreshTokenGenerator.Hash("raw-token"), Arg.Any<CancellationToken>()).Returns(Row(userId, "device-1", DateTime.UtcNow.AddDays(1)));
        _users.GetByIdAsync(userId, Arg.Any<CancellationToken>()).Returns(new WellSpent.Domain.Entities.User { Id = userId, Email = "u@example.com" });
        _jwt.GenerateToken(userId, AuthConstants.AccessTokenLifetime).Returns("new-access-token");
        _users.RecordActivityAsync(userId, Arg.Any<DateTimeOffset>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("db down")));

        var result = await CreateHandler().RefreshToken("raw-token", "device-1", CancellationToken.None);

        Assert.Equal("new-access-token", result.AccessToken);
    }

    [Fact]
    public async Task UnknownToken_ThrowsUnauthorized()
    {
        _refreshTokens.GetByHashAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((WellSpent.Domain.Entities.RefreshToken?)null);

        await Assert.ThrowsAsync<UnauthorizedException>(
            () => CreateHandler().RefreshToken("unknown", "device-1", CancellationToken.None));
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _users.DidNotReceive().RecordActivityAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokedToken_ThrowsUnauthorized_AndRevokesEveryOtherTokenForUser()
    {
        var userId = Guid.NewGuid();
        var row = Row(userId, "device-1", DateTime.UtcNow.AddDays(1), revokedAt: DateTime.UtcNow.AddMinutes(-1));
        _refreshTokens.GetByHashAsync(RefreshTokenGenerator.Hash("stolen-token"), Arg.Any<CancellationToken>()).Returns(row);

        await Assert.ThrowsAsync<UnauthorizedException>(
            () => CreateHandler().RefreshToken("stolen-token", "device-1", CancellationToken.None));
        await _refreshTokens.Received(1).RevokeAllForUserAsync(userId, Arg.Any<CancellationToken>());
        await _refreshTokens.DidNotReceive().IssueAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), Arg.Any<DateTime?>());
    }

    [Fact]
    public async Task ExpiredToken_ThrowsUnauthorized_DoesNotRevokeOtherTokens()
    {
        var userId = Guid.NewGuid();
        var row = Row(userId, "device-1", DateTime.UtcNow.AddMinutes(-1));
        _refreshTokens.GetByHashAsync(RefreshTokenGenerator.Hash("expired-token"), Arg.Any<CancellationToken>()).Returns(row);

        await Assert.ThrowsAsync<UnauthorizedException>(
            () => CreateHandler().RefreshToken("expired-token", "device-1", CancellationToken.None));
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WrongDeviceId_ThrowsUnauthorized_DoesNotLeakTokenExistence()
    {
        var userId = Guid.NewGuid();
        var row = Row(userId, "device-1", DateTime.UtcNow.AddDays(1));
        _refreshTokens.GetByHashAsync(RefreshTokenGenerator.Hash("raw-token"), Arg.Any<CancellationToken>()).Returns(row);

        await Assert.ThrowsAsync<UnauthorizedException>(
            () => CreateHandler().RefreshToken("raw-token", "device-2", CancellationToken.None));
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _refreshTokens.DidNotReceive().RevokeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("disabled", false)]
    [InlineData("blocked", true)]
    [InlineData("blocked", false)]
    public async Task InactiveAccount_ThrowsUnauthorized_AndRevokesEveryToken(string status, bool isActive)
    {
        var userId = Guid.NewGuid();
        var row = Row(userId, "device-1", DateTime.UtcNow.AddDays(1));
        _refreshTokens.GetByHashAsync(RefreshTokenGenerator.Hash("raw-token"), Arg.Any<CancellationToken>()).Returns(row);
        _users.GetByIdAsync(userId, Arg.Any<CancellationToken>()).Returns(new WellSpent.Domain.Entities.User { Id = userId, Email = "u@example.com", Status = status, IsActive = isActive });

        await Assert.ThrowsAsync<UnauthorizedException>(() => CreateHandler().RefreshToken("raw-token", "device-1", CancellationToken.None));

        await _refreshTokens.Received(1).RevokeAllForUserAsync(userId, Arg.Any<CancellationToken>());
        await _refreshTokens.DidNotReceive().IssueAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), Arg.Any<DateTime?>());
    }

    [Fact]
    public async Task SessionOlderThanTheCap_ThrowsUnauthorized_EvenWithAFreshToken()
    {
        var userId = Guid.NewGuid();
        var row = Row(userId, "device-1", DateTime.UtcNow.AddDays(30));
        row.SessionStartedAt = DateTime.UtcNow - AuthConstants.SessionMaxAge - TimeSpan.FromMinutes(1);
        _refreshTokens.GetByHashAsync(RefreshTokenGenerator.Hash("old-session"), Arg.Any<CancellationToken>()).Returns(row);

        await Assert.ThrowsAsync<UnauthorizedException>(() => CreateHandler().RefreshToken("old-session", "device-1", CancellationToken.None));

        await _refreshTokens.Received(1).RevokeAsync(row.Id, Arg.Any<CancellationToken>());
        await _refreshTokens.DidNotReceive().IssueAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), Arg.Any<DateTime?>());
    }

    [Fact]
    public async Task SessionJustUnderTheCap_StillRotates_AndKeepsItsStartDate()
    {
        var userId = Guid.NewGuid();
        var row = Row(userId, "device-1", DateTime.UtcNow.AddDays(30));
        row.SessionStartedAt = DateTime.UtcNow - AuthConstants.SessionMaxAge + TimeSpan.FromHours(1);
        _refreshTokens.GetByHashAsync(RefreshTokenGenerator.Hash("almost-old"), Arg.Any<CancellationToken>()).Returns(row);
        _users.GetByIdAsync(userId, Arg.Any<CancellationToken>()).Returns(new WellSpent.Domain.Entities.User { Id = userId, Email = "u@example.com" });
        _jwt.GenerateToken(userId, AuthConstants.AccessTokenLifetime).Returns("t");

        await CreateHandler().RefreshToken("almost-old", "device-1", CancellationToken.None);

        await _refreshTokens.Received(1).IssueAsync(userId, "device-1", Arg.Any<string>(), row.LifetimeSeconds, Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), row.SessionStartedAt);
    }
}
