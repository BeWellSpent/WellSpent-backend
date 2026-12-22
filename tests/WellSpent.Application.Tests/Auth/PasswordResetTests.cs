using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.AppAttest;
using WellSpent.Application.Auth;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Auth;

public sealed class PasswordResetTests
{
    private const string Ip = "203.0.113.9";
    private const string GoodPassword = "NewPassw0rd!";
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IEmailSender _emailSender = Substitute.For<IEmailSender>();
    private readonly IAuthRateLimiter _limiter = Substitute.For<IAuthRateLimiter>();
    private readonly IRefreshTokenRepository _refresh = Substitute.For<IRefreshTokenRepository>();
    private readonly IPasswordHasher _hasher = Substitute.For<IPasswordHasher>();
    private readonly User _user = new() { Id = Guid.NewGuid(), Email = "ana@example.com", HashedPassword = "old", IsActive = true };

    private AuthService Handler() => new(
        _users, null!, null!, null!, _refresh, null!, NullLogger<AuthService>.Instance, null!, _hasher, null!, _limiter, null!, null!,
        new PasswordResetMailer(_emailSender, NullLogger<PasswordResetMailer>.Instance));

    private static string Hash(Guid id, string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{id}:{code}")));

    private void UserExists() => _users.GetByEmailAsync(_user.Email, Arg.Any<CancellationToken>()).Returns(_user);

    private void StoreSucceeds(bool ok = true) => _users.SetPasswordResetCodeAsync(
        _user.Id, Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(ok);

    private async Task AssertNoEmail() =>
        await _emailSender.DidNotReceive().SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

    // ── forgot ──

    [Fact]
    public async Task Forgot_SendsSixDigitCode_AndStoresOnlyItsHash()
    {
        UserExists(); StoreSucceeds();
        string? stored = null;
        _users.SetPasswordResetCodeAsync(_user.Id, Arg.Do<string>(h => stored = h), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        string? html = null;
        await _emailSender.SendAsync(_user.Email, Arg.Any<string>(), Arg.Do<string>(h => html = h), Arg.Any<CancellationToken>());

        await Handler().ForgotPassword(" Ana@Example.com ", Ip, CancellationToken.None);

        Assert.NotNull(html);
        var code = System.Text.RegularExpressions.Regex.Match(html!, @">(\d{6})<").Groups[1].Value;
        Assert.Equal(6, code.Length);
        Assert.Equal(Hash(_user.Id, code), stored);
        Assert.DoesNotContain(code, stored);
    }

    [Fact]
    public async Task Forgot_UnknownEmail_SucceedsSilently()
    {
        _users.GetByEmailAsync("ghost@example.com", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<User>(new NotFoundException("user", "x")));

        await Handler().ForgotPassword("ghost@example.com", Ip, CancellationToken.None);

        await AssertNoEmail();
    }

    [Fact]
    public async Task Forgot_OAuthOnlyAccount_SucceedsSilently_NothingStored()
    {
        _user.HashedPassword = null;
        UserExists();

        await Handler().ForgotPassword(_user.Email, Ip, CancellationToken.None);

        await AssertNoEmail();
        await _users.DidNotReceive().SetPasswordResetCodeAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Forgot_InactiveAccount_SucceedsSilently()
    {
        _user.IsActive = false;
        UserExists();

        await Handler().ForgotPassword(_user.Email, Ip, CancellationToken.None);

        await AssertNoEmail();
    }

    [Fact]
    public async Task Forgot_WithinCooldown_Throws_NoEmail()
    {
        UserExists(); StoreSucceeds(false);

        await Assert.ThrowsAsync<AppValidationException>(() => Handler().ForgotPassword(_user.Email, Ip, CancellationToken.None));

        await AssertNoEmail();
    }

    [Fact]
    public async Task Forgot_OverTheLimit_ThrowsBeforeAnyLookup()
    {
        _limiter.When(l => l.Hit("forgot:ip", Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>()))
            .Do(_ => throw new TooManyRequestsException("too many attempts, try again later", TimeSpan.FromMinutes(5)));

        await Assert.ThrowsAsync<TooManyRequestsException>(() => Handler().ForgotPassword(_user.Email, Ip, CancellationToken.None));

        await _users.DidNotReceive().GetByEmailAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Forgot_EmailKeyIsHashed()
    {
        UserExists(); StoreSucceeds();

        await Handler().ForgotPassword(_user.Email, Ip, CancellationToken.None);

        _limiter.Received(1).Hit("forgot:email", Arg.Is<string>(k => k.Length == 16 && !k.Contains("ana")), 10, TimeSpan.FromDays(1));
    }

    // ── reset ──

    [Fact]
    public async Task Reset_RightCode_SetsPassword_RevokesSessions()
    {
        UserExists();
        _hasher.Hash(GoodPassword).Returns("new-hash");
        _users.TakePasswordResetAttemptAsync(_user.Id, Arg.Any<DateTime>(), AuthConstants.PasswordResetMaxAttempts, Arg.Any<CancellationToken>())
            .Returns(Hash(_user.Id, "123456"));

        await Handler().ResetPassword(_user.Email, " 123456 ", GoodPassword, Ip, CancellationToken.None);

        await _users.Received(1).CompletePasswordResetAsync(_user.Id, "new-hash", Arg.Any<CancellationToken>());
        await _refresh.Received(1).RevokeAllForUserAsync(_user.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reset_WrongCode_Throws_ChangesNothing()
    {
        UserExists();
        _users.TakePasswordResetAttemptAsync(_user.Id, Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Hash(_user.Id, "123456"));

        await Assert.ThrowsAsync<AppValidationException>(() => Handler().ResetPassword(_user.Email, "654321", GoodPassword, Ip, CancellationToken.None));

        await _users.DidNotReceive().CompletePasswordResetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _refresh.DidNotReceive().RevokeAllForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reset_NoLiveCode_ExpiredOrUsedUp_Throws()
    {
        UserExists();
        _users.TakePasswordResetAttemptAsync(_user.Id, Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns((string?)null);

        var ex = await Assert.ThrowsAsync<AppValidationException>(() => Handler().ResetPassword(_user.Email, "123456", GoodPassword, Ip, CancellationToken.None));

        Assert.Equal("invalid or expired code", ex.Message);
        await _users.DidNotReceive().CompletePasswordResetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reset_UnknownEmail_SameGenericError()
    {
        _users.GetByEmailAsync("ghost@example.com", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<User>(new NotFoundException("user", "x")));

        var ex = await Assert.ThrowsAsync<AppValidationException>(() => Handler().ResetPassword("ghost@example.com", "123456", GoodPassword, Ip, CancellationToken.None));

        Assert.Equal("invalid or expired code", ex.Message);
    }

    [Fact]
    public async Task Reset_WeakPassword_ThrowsBeforeUsingUpAGuess()
    {
        await Assert.ThrowsAsync<AppValidationException>(() => Handler().ResetPassword(_user.Email, "123456", "weak", Ip, CancellationToken.None));

        await _users.DidNotReceive().TakePasswordResetAttemptAsync(Arg.Any<Guid>(), Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reset_OverTheLimit_ThrowsBeforeAnyLookup()
    {
        _limiter.When(l => l.Hit("reset:email", Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>()))
            .Do(_ => throw new TooManyRequestsException("too many attempts, try again later", TimeSpan.FromHours(3)));

        await Assert.ThrowsAsync<TooManyRequestsException>(() => Handler().ResetPassword(_user.Email, "123456", GoodPassword, Ip, CancellationToken.None));

        await _users.DidNotReceive().GetByEmailAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
