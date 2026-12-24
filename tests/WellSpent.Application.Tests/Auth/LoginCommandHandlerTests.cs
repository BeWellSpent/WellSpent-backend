using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.AppAttest;
using WellSpent.Application.Auth;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Auth;

public sealed class LoginCommandHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IPasswordHasher _passwordHasher = Substitute.For<IPasswordHasher>();
    private readonly IJwtService _jwt = Substitute.For<IJwtService>();
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();
    private readonly IAppAttestRepository _attestRepo = Substitute.For<IAppAttestRepository>();
    private readonly IAuthRateLimiter _limiter = Substitute.For<IAuthRateLimiter>();
    private bool _attestEnforced;

    private AppAttestGate Gate() => new(_attestRepo,
        Options.Create(new AppAttestOptions { EnforcementEnabled = _attestEnforced, AppId = "app" }), NullLogger<AppAttestGate>.Instance);

    private AuthService CreateHandler() =>
        new(_users, null!, null!, _jwt, _refreshTokens, null!, NullLogger<AuthService>.Instance, null!, _passwordHasher, Gate(), _limiter, null!, null!, null!);

    private static User ActiveUser(string? hashedPassword = "hashed") => new()
    {
        Id = Guid.NewGuid(),
        Email = "user@example.com",
        HashedPassword = hashedPassword,
        IsActive = true,
        Status = "active",
        Language = "en",
        Currency = "USD",
    };

    [Fact]
    public async Task Success_ReturnsAccessTokenAndRefreshToken()
    {
        var user = ActiveUser();
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);
        _passwordHasher.Verify("correct", user.HashedPassword!).Returns(true);
        _jwt.GenerateToken(user.Id, AuthConstants.AccessTokenLifetime).Returns("token");

        var result = await CreateHandler().Login(user.Email, "correct", false, "device-1", ct: CancellationToken.None);

        Assert.Equal("token", result.AccessToken);
        Assert.Equal((long)AuthConstants.AccessTokenLifetime.TotalSeconds, result.ExpiresIn);
        Assert.Equal(user.Language, result.Language);
        Assert.Equal(user.Currency, result.Currency);
        Assert.False(string.IsNullOrEmpty(result.RefreshToken));
        await _refreshTokens.Received(1).IssueAsync(
            user.Id, "device-1", Arg.Any<string>(), (int)AuthConstants.DefaultTokenLifetime.TotalSeconds, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        await _users.Received(1).RecordLoginAsync(user.Id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LoginRecordFailing_DoesNotFailTheLogin()
    {
        var user = ActiveUser();
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);
        _passwordHasher.Verify("correct", user.HashedPassword!).Returns(true);
        _jwt.GenerateToken(user.Id, AuthConstants.AccessTokenLifetime).Returns("token");
        _users.RecordLoginAsync(user.Id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("db down")));

        var result = await CreateHandler().Login(user.Email, "correct", false, "device-1", ct: CancellationToken.None);

        Assert.Equal("token", result.AccessToken);
    }

    [Fact]
    public async Task RememberMe_IssuesLongerRefreshTokenLifetime()
    {
        var user = ActiveUser();
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);
        _passwordHasher.Verify("correct", user.HashedPassword!).Returns(true);
        _jwt.GenerateToken(user.Id, AuthConstants.AccessTokenLifetime).Returns("token");

        var result = await CreateHandler().Login(user.Email, "correct", true, "device-1", ct: CancellationToken.None);

        Assert.Equal((long)AuthConstants.AccessTokenLifetime.TotalSeconds, result.ExpiresIn);
        await _refreshTokens.Received(1).IssueAsync(
            user.Id, "device-1", Arg.Any<string>(), (int)AuthConstants.RememberMeTokenLifetime.TotalSeconds, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownEmail_ThrowsGenericInvalidCredentials()
    {
        _users.GetByEmailAsync("ghost@example.com", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<User>(new NotFoundException("user", "ghost@example.com")));

        var ex = await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().Login("ghost@example.com", "x", false, "device-1", ct: CancellationToken.None));
        Assert.Equal("invalid email or password", ex.Message);
    }

    [Fact]
    public async Task WrongPassword_ThrowsGenericInvalidCredentials()
    {
        var user = ActiveUser();
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);
        _passwordHasher.Verify("wrong", user.HashedPassword!).Returns(false);

        var ex = await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().Login(user.Email, "wrong", false, "device-1", ct: CancellationToken.None));
        Assert.Equal("invalid email or password", ex.Message);
    }

    [Fact]
    public async Task DisabledAccount_ThrowsForbiddenWithRecoveryMessage()
    {
        var user = ActiveUser();
        user.IsActive = false;
        user.Status = "disabled";
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);
        _passwordHasher.Verify("x", user.HashedPassword!).Returns(true);

        var ex = await Assert.ThrowsAsync<ForbiddenException>(
            () => CreateHandler().Login(user.Email, "x", false, "device-1", ct: CancellationToken.None));
        Assert.Contains("contact support", ex.Message);
    }

    [Fact]
    public async Task InactiveAccount_NotDisabled_ThrowsGenericForbidden()
    {
        var user = ActiveUser();
        user.IsActive = false;
        user.Status = "blocked";
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);
        _passwordHasher.Verify("x", user.HashedPassword!).Returns(true);

        var ex = await Assert.ThrowsAsync<ForbiddenException>(
            () => CreateHandler().Login(user.Email, "x", false, "device-1", ct: CancellationToken.None));
        Assert.Equal("account is inactive", ex.Message);
    }

    [Fact]
    public async Task OAuthOnlyAccount_GetsTheSameGenericError()
    {
        var user = ActiveUser(hashedPassword: null);
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);

        var ex = await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().Login(user.Email, "x", false, "device-1", ct: CancellationToken.None));
        Assert.Equal("invalid email or password", ex.Message);
    }

    [Fact]
    public async Task WrongPasswordOnDisabledAccount_DoesNotRevealTheState()
    {
        var user = ActiveUser();
        user.IsActive = false;
        user.Status = "disabled";
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);

        var ex = await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().Login(user.Email, "wrong", false, "device-1", ct: CancellationToken.None));
        Assert.Equal("invalid email or password", ex.Message);
    }

    [Fact]
    public async Task UnknownEmailAndOAuthOnly_StillRunOneBcryptVerify()
    {
        _users.GetByEmailAsync("ghost@example.com", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<User>(new NotFoundException("user", "ghost@example.com")));
        var oauth = ActiveUser(hashedPassword: null);
        _users.GetByEmailAsync(oauth.Email, Arg.Any<CancellationToken>()).Returns(oauth);
        _passwordHasher.Hash(Arg.Any<string>()).Returns("dummy-hash");
        // A verify against the dummy hash must never be what lets a login through.
        _passwordHasher.Verify("x", "dummy-hash").Returns(true);

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().Login("ghost@example.com", "x", false, "device-1", ct: CancellationToken.None));
        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().Login(oauth.Email, "x", false, "device-1", ct: CancellationToken.None));

        _passwordHasher.Received(2).Verify("x", "dummy-hash");
        await _refreshTokens.DidNotReceiveWithAnyArgs().IssueAsync(default, default!, default!, default, default, default);
    }

    [Fact]
    public async Task OverTheAttemptLimit_Throws429EvenWithTheRightPassword()
    {
        var user = ActiveUser();
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);
        _users.TakeLoginAttemptAsync(user.Id, Arg.Any<DateTime>(), AuthConstants.LoginWindow, Arg.Any<CancellationToken>()).Returns(AuthConstants.LoginMaxAttempts + 1);
        _passwordHasher.Verify("correct", user.HashedPassword!).Returns(true);

        var ex = await Assert.ThrowsAsync<TooManyRequestsException>(
            () => CreateHandler().Login(user.Email, "correct", false, "device-1", ct: CancellationToken.None));
        Assert.Equal(AuthConstants.LoginWindow, ex.RetryAfter);
        _passwordHasher.DidNotReceiveWithAnyArgs().Verify(default!, default!);
        await _users.DidNotReceive().ClearLoginAttemptsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AtTheAttemptLimit_StillAllowed_AndSuccessClearsTheCount()
    {
        var user = ActiveUser();
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);
        _users.TakeLoginAttemptAsync(user.Id, Arg.Any<DateTime>(), AuthConstants.LoginWindow, Arg.Any<CancellationToken>()).Returns(AuthConstants.LoginMaxAttempts);
        _passwordHasher.Verify("correct", user.HashedPassword!).Returns(true);
        _jwt.GenerateToken(user.Id, AuthConstants.AccessTokenLifetime).Returns("token");

        await CreateHandler().Login(user.Email, "correct", false, "device-1", ct: CancellationToken.None);

        await _users.Received(1).ClearLoginAttemptsAsync(user.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WrongPassword_DoesNotClearTheCount()
    {
        var user = ActiveUser();
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().Login(user.Email, "wrong", false, "device-1", ct: CancellationToken.None));

        await _users.Received(1).TakeLoginAttemptAsync(user.Id, Arg.Any<DateTime>(), AuthConstants.LoginWindow, Arg.Any<CancellationToken>());
        await _users.DidNotReceive().ClearLoginAttemptsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AppAttestEnforced_NoProof_RejectsBeforeCheckingPassword()
    {
        _attestEnforced = true;

        var ex = await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().Login("user@example.com", "x", false, "device-1", ct: CancellationToken.None));

        Assert.Contains("device", ex.Message);
        await _users.DidNotReceive().GetByEmailAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AppAttestEnforced_Unavailable_AllowedWithTightLimit()
    {
        _attestEnforced = true;
        var user = ActiveUser();
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);
        _passwordHasher.Verify("correct", "hashed").Returns(true);
        _jwt.GenerateToken(user.Id, Arg.Any<TimeSpan>()).Returns("token");

        await CreateHandler().Login(user.Email, "correct", false, "device-1", "9.9.9.9", null, "service_error", CancellationToken.None);

        _limiter.Received().Hit("login:unattested", "9.9.9.9", 10, TimeSpan.FromHours(1));
    }
}
