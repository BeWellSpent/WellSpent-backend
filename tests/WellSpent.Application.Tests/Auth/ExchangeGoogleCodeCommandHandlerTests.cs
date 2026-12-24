using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Auth;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Auth;

public sealed class ExchangeGoogleCodeCommandHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IGoogleOAuthClient _google = Substitute.For<IGoogleOAuthClient>();
    private readonly IJwtService _jwt = Substitute.For<IJwtService>();
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();

    private AuthService CreateHandler() =>
        new(_users, null!, null!, _jwt, _refreshTokens, null!, NullLogger<AuthService>.Instance, _google, null!, null!, null!, null!, null!, null!);

    private static ExchangeGoogleCodeCommand Command() => new("code", "redirect", "en", "USD", "device-1");

    [Fact]
    public async Task CodeVerifier_IsPassedToGoogle()
    {
        _google.ExchangeCodeAsync("code", "verifier", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<GoogleUserInfo>(new HttpRequestException("stop here")));

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().Handle(Command() with { CodeVerifier = "verifier" }, CancellationToken.None));

        await _google.Received(1).ExchangeCodeAsync("code", "verifier", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GoogleRejectsTheCode_IsAValidationErrorNotA500()
    {
        _google.ExchangeCodeAsync("code", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<GoogleUserInfo>(new HttpRequestException("400 invalid_grant")));

        var ex = await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().Handle(Command(), CancellationToken.None));
        Assert.Equal("invalid Google sign-in", ex.Message);
    }

    [Fact]
    public async Task BrandNewUser_CreatesVerifiedUserAndLinksAccount()
    {
        _google.ExchangeCodeAsync("code", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new GoogleUserInfo("google-sub", "new@example.com", "First", "Last", true));
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderGoogle, "google-sub", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OAuthAccount>(new NotFoundException("oauth_account", "google:google-sub")));
        _users.GetByEmailAsync("new@example.com", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<User>(new NotFoundException("user", "new@example.com")));
        var created = new User { Id = Guid.NewGuid(), Email = "new@example.com", Language = "en", Currency = "USD" };
        _users.CreateAsync(Arg.Any<User>(), Arg.Any<CancellationToken>()).Returns(created);
        _jwt.GenerateToken(created.Id, AuthConstants.AccessTokenLifetime).Returns("token");

        var result = await CreateHandler().Handle(Command(), CancellationToken.None);

        Assert.True(result.IsNewUser);
        Assert.Equal("token", result.AccessToken);
        Assert.False(string.IsNullOrEmpty(result.RefreshToken));
        await _users.Received(1).MarkVerifiedAsync(created.Id, Arg.Any<CancellationToken>());
        await _users.Received(1).RecordLoginAsync(created.Id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await _users.Received(1).CreateOAuthAccountAsync(
            Arg.Is<OAuthAccount>(o => o.OauthName == AuthConstants.OauthProviderGoogle && o.AccountId == "google-sub"),
            Arg.Any<CancellationToken>());
        await _refreshTokens.Received(1).IssueAsync(
            created.Id, "device-1", Arg.Any<string>(), (int)AuthConstants.RememberMeTokenLifetime.TotalSeconds,
            Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), Arg.Any<DateTime?>());
    }

    [Fact]
    public async Task ExistingEmailPasswordUser_LinksAndAutoVerifies_IsNotNewUser()
    {
        _google.ExchangeCodeAsync("code", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new GoogleUserInfo("google-sub", "existing@example.com", "First", "Last", true));
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderGoogle, "google-sub", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OAuthAccount>(new NotFoundException("oauth_account", "google:google-sub")));
        var existing = new User { Id = Guid.NewGuid(), Email = "existing@example.com", Language = "es", Currency = "ARS" };
        _users.GetByEmailAsync("existing@example.com", Arg.Any<CancellationToken>()).Returns(existing);
        _jwt.GenerateToken(existing.Id, AuthConstants.AccessTokenLifetime).Returns("token");

        var result = await CreateHandler().Handle(Command(), CancellationToken.None);

        Assert.False(result.IsNewUser);
        Assert.Equal("es", result.Language);
        await _users.Received(1).MarkVerifiedAsync(existing.Id, Arg.Any<CancellationToken>());
        await _users.DidNotReceive().CreateAsync(Arg.Any<User>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReturningOAuthUser_ResolvedBySub_SkipsCreation()
    {
        _google.ExchangeCodeAsync("code", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new GoogleUserInfo("google-sub", "existing@example.com", "First", "Last", true));
        var existingUserId = Guid.NewGuid();
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderGoogle, "google-sub", Arg.Any<CancellationToken>())
            .Returns(new OAuthAccount { Id = Guid.NewGuid(), UserId = existingUserId, OauthName = "google", AccountId = "google-sub", AccountEmail = "existing@example.com" });
        var existing = new User { Id = existingUserId, Email = "existing@example.com", Language = "en", Currency = "USD" };
        _users.GetByIdAsync(existingUserId, Arg.Any<CancellationToken>()).Returns(existing);
        _jwt.GenerateToken(existingUserId, AuthConstants.AccessTokenLifetime).Returns("token");

        var result = await CreateHandler().Handle(Command(), CancellationToken.None);

        Assert.False(result.IsNewUser);
        await _users.DidNotReceive().CreateOAuthAccountAsync(Arg.Any<OAuthAccount>(), Arg.Any<CancellationToken>());
    }

    private void NoGoogleLink(string email, bool emailVerified = true)
    {
        _google.ExchangeCodeAsync("code", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new GoogleUserInfo("google-sub", email, "First", "Last", emailVerified));
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderGoogle, "google-sub", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OAuthAccount>(new NotFoundException("oauth_account", "google:google-sub")));
    }

    [Fact]
    public async Task UnverifiedGoogleEmail_NewUser_Rejected_NothingCreated()
    {
        NoGoogleLink("new@example.com", emailVerified: false);

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().Handle(Command(), CancellationToken.None));

        await _users.DidNotReceive().CreateAsync(Arg.Any<User>(), Arg.Any<CancellationToken>());
        await _users.DidNotReceive().CreateOAuthAccountAsync(Arg.Any<OAuthAccount>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnverifiedGoogleEmail_ExistingAccount_Rejected_NotLinked()
    {
        NoGoogleLink("existing@example.com", emailVerified: false);
        _users.GetByEmailAsync("existing@example.com", Arg.Any<CancellationToken>())
            .Returns(new User { Id = Guid.NewGuid(), Email = "existing@example.com", HashedPassword = "hash" });

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().Handle(Command(), CancellationToken.None));

        await _users.DidNotReceive().MarkVerifiedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _users.DidNotReceive().CreateOAuthAccountAsync(Arg.Any<OAuthAccount>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReturningUser_ResolvedBySub_SignsInEvenIfEmailNowUnverified()
    {
        var userId = Guid.NewGuid();
        _google.ExchangeCodeAsync("code", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new GoogleUserInfo("google-sub", "existing@example.com", "First", "Last", false));
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderGoogle, "google-sub", Arg.Any<CancellationToken>())
            .Returns(new OAuthAccount { Id = Guid.NewGuid(), UserId = userId, OauthName = "google", AccountId = "google-sub", AccountEmail = "existing@example.com" });
        _users.GetByIdAsync(userId, Arg.Any<CancellationToken>()).Returns(new User { Id = userId, Email = "existing@example.com", Language = "en", Currency = "USD" });
        _jwt.GenerateToken(userId, AuthConstants.AccessTokenLifetime).Returns("token");

        var result = await CreateHandler().Handle(Command(), CancellationToken.None);

        Assert.Equal("token", result.AccessToken);
    }

    [Fact]
    public async Task LinkingToUnverifiedPasswordAccount_DropsPasswordAndRevokesSessions()
    {
        NoGoogleLink("victim@example.com");
        var squatter = new User { Id = Guid.NewGuid(), Email = "victim@example.com", HashedPassword = "attacker-hash", IsVerified = false, Language = "en", Currency = "USD" };
        _users.GetByEmailAsync("victim@example.com", Arg.Any<CancellationToken>()).Returns(squatter);
        _jwt.GenerateToken(squatter.Id, AuthConstants.AccessTokenLifetime).Returns("token");

        await CreateHandler().Handle(Command(), CancellationToken.None);

        await _users.Received(1).ClearPasswordAsync(squatter.Id, Arg.Any<CancellationToken>());
        await _refreshTokens.Received(1).RevokeAllForUserAsync(squatter.Id, Arg.Any<CancellationToken>());
        await _users.Received(1).MarkVerifiedAsync(squatter.Id, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, "hash")]   // verified owner keeps their password
    [InlineData(false, null)]    // nothing to drop on an OAuth-only account
    public async Task LinkingToOtherAccounts_KeepsCredentials(bool isVerified, string? hash)
    {
        NoGoogleLink("owner@example.com");
        var owner = new User { Id = Guid.NewGuid(), Email = "owner@example.com", HashedPassword = hash, IsVerified = isVerified, Language = "en", Currency = "USD" };
        _users.GetByEmailAsync("owner@example.com", Arg.Any<CancellationToken>()).Returns(owner);
        _jwt.GenerateToken(owner.Id, AuthConstants.AccessTokenLifetime).Returns("token");

        await CreateHandler().Handle(Command(), CancellationToken.None);

        await _users.DidNotReceive().ClearPasswordAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("disabled", false)]
    [InlineData("blocked", true)]
    public async Task ReturningUser_NotActive_IsRefused_NoSessionIssued(string status, bool isActive)
    {
        var userId = Guid.NewGuid();
        _google.ExchangeCodeAsync("code", Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new GoogleUserInfo("google-sub", "gone@example.com", "First", "Last", true));
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderGoogle, "google-sub", Arg.Any<CancellationToken>())
            .Returns(new OAuthAccount { Id = Guid.NewGuid(), UserId = userId, OauthName = "google", AccountId = "google-sub", AccountEmail = "gone@example.com" });
        _users.GetByIdAsync(userId, Arg.Any<CancellationToken>()).Returns(new User { Id = userId, Email = "gone@example.com", Status = status, IsActive = isActive });

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateHandler().Handle(Command(), CancellationToken.None));

        await _refreshTokens.DidNotReceive().IssueAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), Arg.Any<DateTime?>());
        await _users.DidNotReceive().RecordLoginAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("disabled", false)]
    [InlineData("blocked", true)]
    public async Task EmailMatchesNotActiveAccount_IsRefused_NotLinkedOrVerified(string status, bool isActive)
    {
        NoGoogleLink("gone@example.com");
        _users.GetByEmailAsync("gone@example.com", Arg.Any<CancellationToken>())
            .Returns(new User { Id = Guid.NewGuid(), Email = "gone@example.com", HashedPassword = "hash", Status = status, IsActive = isActive });

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateHandler().Handle(Command(), CancellationToken.None));

        await _users.DidNotReceive().MarkVerifiedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _users.DidNotReceive().ClearPasswordAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _users.DidNotReceive().CreateOAuthAccountAsync(Arg.Any<OAuthAccount>(), Arg.Any<CancellationToken>());
    }
}

// Test-side stand-in for the removed request record, so cases keep building commands with `with { }`.
internal sealed record ExchangeGoogleCodeCommand(string Code, string RedirectUri, // unused — mirrors the Go service method exactly, which receives but never reads it (the redirect URI is fixed at GoogleOAuth construction, not per-call)
    string Language, string Currency, string DeviceId, string? CodeVerifier = null);

internal static class ExchangeGoogleCodeCommandExtensions
{
    public static Task<ExchangeGoogleCodeResult> Handle(this AuthService service, ExchangeGoogleCodeCommand c, CancellationToken ct) =>
        service.ExchangeGoogleCode(c.Code, c.RedirectUri, c.Language, c.Currency, c.DeviceId, c.CodeVerifier, ct);
}
