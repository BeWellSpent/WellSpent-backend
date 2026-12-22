using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.AppAttest;
using WellSpent.Application.Auth;
using WellSpent.Application.Common;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Auth;

public sealed class ResendVerificationEmailCommandHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IEmailSender _emailSender = Substitute.For<IEmailSender>();
    private readonly IAuthRateLimiter _limiter = Substitute.For<IAuthRateLimiter>();
    private const string Ip = "203.0.113.9";

    private AuthService CreateHandler()
    {
        var options = Options.Create(new AuthOptions { FrontendUrl = "http://localhost:3000" });
        var mailer = new VerificationMailer(_users, _emailSender, options, NullLogger<VerificationMailer>.Instance);
        return new AuthService(_users, null!, null!, null!, null!, null!, NullLogger<AuthService>.Instance, null!, null!, null!, _limiter, null!, mailer, null!);
    }

    [Fact]
    public async Task UnknownEmail_SilentlySucceeds_NoEmailSent()
    {
        _users.GetByEmailAsync("ghost@example.com", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<User>(new NotFoundException("user", "ghost@example.com")));

        await CreateHandler().ResendVerificationEmail("ghost@example.com", Ip, CancellationToken.None);

        await _emailSender.DidNotReceive().SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AlreadyVerified_SilentlySucceeds_NoEmailSent()
    {
        var user = new User { Id = Guid.NewGuid(), Email = "verified@example.com", IsVerified = true };
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);

        await CreateHandler().ResendVerificationEmail(user.Email, Ip, CancellationToken.None);

        await _emailSender.DidNotReceive().SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithinCooldown_ThrowsAppValidationException()
    {
        var user = new User
        {
            Id = Guid.NewGuid(), Email = "unverified@example.com", IsVerified = false,
            EmailVerificationLastSentAt = DateTime.UtcNow.AddSeconds(-10),
        };
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);

        await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().ResendVerificationEmail(user.Email, Ip, CancellationToken.None));
    }

    [Fact]
    public async Task PastCooldown_SendsFreshEmail()
    {
        var user = new User
        {
            Id = Guid.NewGuid(), Email = "unverified@example.com", IsVerified = false,
            EmailVerificationLastSentAt = DateTime.UtcNow.AddMinutes(-5),
        };
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);

        await CreateHandler().ResendVerificationEmail(user.Email, Ip, CancellationToken.None);

        await _emailSender.Received(1).SendAsync(user.Email, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NeverSentBefore_SendsEmail()
    {
        var user = new User { Id = Guid.NewGuid(), Email = "unverified@example.com", IsVerified = false, EmailVerificationLastSentAt = null };
        _users.GetByEmailAsync(user.Email, Arg.Any<CancellationToken>()).Returns(user);

        await CreateHandler().ResendVerificationEmail(user.Email, Ip, CancellationToken.None);

        await _emailSender.Received(1).SendAsync(user.Email, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Limits_AreHitPerIpAndPerHashedAddress_EvenForAnUnknownEmail()
    {
        _users.GetByEmailAsync("ghost@example.com", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<User>(new NotFoundException("user", "ghost@example.com")));

        await CreateHandler().ResendVerificationEmail("  Ghost@Example.com ", Ip, CancellationToken.None);

        _limiter.Received(1).Hit("resend:ip", Ip, 10, TimeSpan.FromHours(1));
        _limiter.Received(1).Hit("resend:email", Arg.Is<string>(k => k.Length == 16 && !k.Contains("ghost", StringComparison.OrdinalIgnoreCase)), 5, TimeSpan.FromDays(1));
    }

    [Fact]
    public async Task SameAddressInDifferentCase_SharesOneEmailBucket()
    {
        var keys = new List<string>();
        _limiter.When(l => l.Hit("resend:email", Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>()))
            .Do(c => keys.Add(c.ArgAt<string>(1)));
        _users.GetByEmailAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<User>(new NotFoundException("user", "x")));

        await CreateHandler().ResendVerificationEmail("A@Example.com", Ip, CancellationToken.None);
        await CreateHandler().ResendVerificationEmail("a@example.com ", Ip, CancellationToken.None);

        Assert.Equal(2, keys.Count);
        Assert.Equal(keys[0], keys[1]);
    }

    [Fact]
    public async Task OverTheIpLimit_Throws_BeforeAnyLookupOrEmail()
    {
        _limiter.When(l => l.Hit("resend:ip", Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>()))
            .Do(_ => throw new TooManyRequestsException("too many attempts, try again later", TimeSpan.FromMinutes(5)));

        await Assert.ThrowsAsync<TooManyRequestsException>(
            () => CreateHandler().ResendVerificationEmail("someone@example.com", Ip, CancellationToken.None));

        await _users.DidNotReceive().GetByEmailAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _emailSender.DidNotReceive().SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OverTheAddressLimit_Throws_BeforeAnyLookupOrEmail()
    {
        _limiter.When(l => l.Hit("resend:email", Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>()))
            .Do(_ => throw new TooManyRequestsException("too many attempts, try again later", TimeSpan.FromHours(3)));

        await Assert.ThrowsAsync<TooManyRequestsException>(
            () => CreateHandler().ResendVerificationEmail("victim@example.com", Ip, CancellationToken.None));

        await _users.DidNotReceive().GetByEmailAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _emailSender.DidNotReceive().SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
