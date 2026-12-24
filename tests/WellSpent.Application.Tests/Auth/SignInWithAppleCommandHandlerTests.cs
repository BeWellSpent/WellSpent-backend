using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Auth;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Auth;

public sealed class SignInWithAppleCommandHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IAppleAuthClient _apple = Substitute.For<IAppleAuthClient>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();
    private readonly IJwtService _jwt = Substitute.For<IJwtService>();
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();

    private AuthService CreateHandler(string encryptionKey = "") =>
        new(_users, _apple, _crypto, _jwt, _refreshTokens, Options.Create(new AuthOptions { EncryptionKey = encryptionKey }), NullLogger<AuthService>.Instance, null!, null!, null!, null!, null!, null!, null!);

    private static SignInWithAppleCommand Command(string authCode = "") =>
        new("identity-token", authCode, "First", "Last", "en", "USD", "device-1");

    [Fact]
    public async Task NoEmailInToken_ThrowsAppValidationException()
    {
        _apple.VerifyIdentityTokenAsync("identity-token", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("sub", "", true, false));

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().Handle(Command(), CancellationToken.None));
    }

    [Fact]
    public async Task Nonce_IsPassedToTheVerifier()
    {
        _apple.VerifyIdentityTokenAsync("identity-token", "raw-nonce", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<AppleIdentity>(new Exception("nonce mismatch")));

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().Handle(Command() with { Nonce = "raw-nonce" }, CancellationToken.None));

        await _apple.Received(1).VerifyIdentityTokenAsync("identity-token", "raw-nonce", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidToken_ThrowsAppValidationException()
    {
        _apple.VerifyIdentityTokenAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<AppleIdentity>(new Exception("bad signature")));

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().Handle(Command(), CancellationToken.None));
    }

    [Fact]
    public async Task BrandNewUser_CreatesVerifiedUserAndLinksAccount()
    {
        _apple.VerifyIdentityTokenAsync("identity-token", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("apple-sub", "new@example.com", true, false));
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderApple, "apple-sub", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OAuthAccount>(new NotFoundException("oauth_account", "apple:apple-sub")));
        _users.GetByEmailAsync("new@example.com", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<User>(new NotFoundException("user", "new@example.com")));
        var created = new User { Id = Guid.NewGuid(), Email = "new@example.com", Language = "en", Currency = "USD" };
        _users.CreateAsync(Arg.Any<User>(), Arg.Any<CancellationToken>()).Returns(created);
        var linked = new OAuthAccount { Id = Guid.NewGuid(), UserId = created.Id, OauthName = "apple", AccountId = "apple-sub", AccountEmail = "new@example.com" };
        _users.CreateOAuthAccountAsync(Arg.Any<OAuthAccount>(), Arg.Any<CancellationToken>()).Returns(linked);
        _jwt.GenerateToken(created.Id, AuthConstants.AccessTokenLifetime).Returns("token");

        var result = await CreateHandler().Handle(Command(), CancellationToken.None);

        Assert.True(result.IsNewUser);
        Assert.False(string.IsNullOrEmpty(result.SessionRefreshToken));
        await _users.Received(1).MarkVerifiedAsync(created.Id, Arg.Any<CancellationToken>());
        await _users.Received(1).RecordLoginAsync(created.Id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await _refreshTokens.Received(1).IssueAsync(
            created.Id, "device-1", Arg.Any<string>(), (int)AuthConstants.RememberMeTokenLifetime.TotalSeconds,
            Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExistingEmailUser_UnverifiedByApple_Rejected()
    {
        _apple.VerifyIdentityTokenAsync("identity-token", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("apple-sub", "existing@example.com", EmailVerified: false, false));
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderApple, "apple-sub", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OAuthAccount>(new NotFoundException("oauth_account", "apple:apple-sub")));
        _users.GetByEmailAsync("existing@example.com", Arg.Any<CancellationToken>())
            .Returns(new User { Id = Guid.NewGuid(), Email = "existing@example.com", IsActive = true });

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().Handle(Command(), CancellationToken.None));
        await _users.DidNotReceive().CreateOAuthAccountAsync(Arg.Any<OAuthAccount>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExistingEmailUser_VerifiedByApple_LinksWithoutCreating()
    {
        _apple.VerifyIdentityTokenAsync("identity-token", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("apple-sub", "existing@example.com", EmailVerified: true, false));
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderApple, "apple-sub", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OAuthAccount>(new NotFoundException("oauth_account", "apple:apple-sub")));
        var existing = new User { Id = Guid.NewGuid(), Email = "existing@example.com", IsActive = true, Language = "en", Currency = "USD" };
        _users.GetByEmailAsync("existing@example.com", Arg.Any<CancellationToken>()).Returns(existing);
        var linked = new OAuthAccount { Id = Guid.NewGuid(), UserId = existing.Id, OauthName = "apple", AccountId = "apple-sub", AccountEmail = existing.Email };
        _users.CreateOAuthAccountAsync(Arg.Any<OAuthAccount>(), Arg.Any<CancellationToken>()).Returns(linked);
        _jwt.GenerateToken(existing.Id, AuthConstants.AccessTokenLifetime).Returns("token");

        var result = await CreateHandler().Handle(Command(), CancellationToken.None);

        Assert.False(result.IsNewUser);
        await _users.DidNotReceive().CreateAsync(Arg.Any<User>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExistingInactiveUser_LinkPath_Rejected()
    {
        _apple.VerifyIdentityTokenAsync("identity-token", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("apple-sub", "existing@example.com", EmailVerified: true, false));
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderApple, "apple-sub", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OAuthAccount>(new NotFoundException("oauth_account", "apple:apple-sub")));
        _users.GetByEmailAsync("existing@example.com", Arg.Any<CancellationToken>())
            .Returns(new User { Id = Guid.NewGuid(), Email = "existing@example.com", IsActive = false });

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateHandler().Handle(Command(), CancellationToken.None));
    }

    [Fact]
    public async Task ReturningAppleUser_InactiveAccount_Rejected()
    {
        _apple.VerifyIdentityTokenAsync("identity-token", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("apple-sub", "existing@example.com", true, false));
        var userId = Guid.NewGuid();
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderApple, "apple-sub", Arg.Any<CancellationToken>())
            .Returns(new OAuthAccount { Id = Guid.NewGuid(), UserId = userId, OauthName = "apple", AccountId = "apple-sub", AccountEmail = "existing@example.com" });
        _users.GetByIdAsync(userId, Arg.Any<CancellationToken>())
            .Returns(new User { Id = userId, Email = "existing@example.com", IsActive = false });

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateHandler().Handle(Command(), CancellationToken.None));
    }

    [Fact]
    public async Task RefreshTokenExchangeFailure_IsSwallowed_SignInStillSucceeds()
    {
        _apple.VerifyIdentityTokenAsync("identity-token", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("apple-sub", "existing@example.com", true, false));
        var userId = Guid.NewGuid();
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderApple, "apple-sub", Arg.Any<CancellationToken>())
            .Returns(new OAuthAccount { Id = Guid.NewGuid(), UserId = userId, OauthName = "apple", AccountId = "apple-sub", AccountEmail = "existing@example.com" });
        var user = new User { Id = userId, Email = "existing@example.com", IsActive = true, Language = "en", Currency = "USD" };
        _users.GetByIdAsync(userId, Arg.Any<CancellationToken>()).Returns(user);
        _apple.ExchangeCodeAsync("auth-code", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string>(new AppleKeyNotConfiguredException()));
        _jwt.GenerateToken(userId, AuthConstants.AccessTokenLifetime).Returns("token");

        var result = await CreateHandler().Handle(Command(authCode: "auth-code"), CancellationToken.None);

        Assert.Equal("token", result.AccessToken);
    }

    [Fact]
    public async Task LinkingToUnverifiedPasswordAccount_DropsPasswordAndRevokesSessions()
    {
        _apple.VerifyIdentityTokenAsync("identity-token", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("apple-sub", "victim@example.com", EmailVerified: true, false));
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderApple, "apple-sub", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OAuthAccount>(new NotFoundException("oauth_account", "apple:apple-sub")));
        var squatter = new User { Id = Guid.NewGuid(), Email = "victim@example.com", HashedPassword = "attacker-hash", IsVerified = false, IsActive = true, Language = "en", Currency = "USD" };
        _users.GetByEmailAsync("victim@example.com", Arg.Any<CancellationToken>()).Returns(squatter);
        _users.CreateOAuthAccountAsync(Arg.Any<OAuthAccount>(), Arg.Any<CancellationToken>())
            .Returns(new OAuthAccount { Id = Guid.NewGuid(), UserId = squatter.Id, OauthName = "apple", AccountId = "apple-sub", AccountEmail = "x@example.com" });
        _jwt.GenerateToken(squatter.Id, AuthConstants.AccessTokenLifetime).Returns("token");

        await CreateHandler().Handle(Command(), CancellationToken.None);

        await _users.Received(1).ClearPasswordAsync(squatter.Id, Arg.Any<CancellationToken>());
        await _refreshTokens.Received(1).RevokeAllForUserAsync(squatter.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkingToVerifiedPasswordAccount_KeepsPassword()
    {
        _apple.VerifyIdentityTokenAsync("identity-token", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("apple-sub", "owner@example.com", EmailVerified: true, false));
        _users.GetOAuthAccountAsync(AuthConstants.OauthProviderApple, "apple-sub", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OAuthAccount>(new NotFoundException("oauth_account", "apple:apple-sub")));
        var owner = new User { Id = Guid.NewGuid(), Email = "owner@example.com", HashedPassword = "hash", IsVerified = true, IsActive = true, Language = "en", Currency = "USD" };
        _users.GetByEmailAsync("owner@example.com", Arg.Any<CancellationToken>()).Returns(owner);
        _users.CreateOAuthAccountAsync(Arg.Any<OAuthAccount>(), Arg.Any<CancellationToken>())
            .Returns(new OAuthAccount { Id = Guid.NewGuid(), UserId = owner.Id, OauthName = "apple", AccountId = "apple-sub", AccountEmail = "x@example.com" });
        _jwt.GenerateToken(owner.Id, AuthConstants.AccessTokenLifetime).Returns("token");

        await CreateHandler().Handle(Command(), CancellationToken.None);

        await _users.DidNotReceive().ClearPasswordAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }
}

// Test-side stand-in for the removed request record, so cases keep building commands with `with { }`.
internal sealed record SignInWithAppleCommand(string IdentityToken, string AuthorizationCode, string FirstName, // Apple supplies the name ONLY on the very first authorization, never again — written at creation time and never overwritten
    string LastName, string Language, string Currency, string DeviceId, string? Nonce = null);

internal static class SignInWithAppleCommandExtensions
{
    public static Task<SignInWithAppleResult> Handle(this AuthService service, SignInWithAppleCommand c, CancellationToken ct) =>
        service.SignInWithApple(c.IdentityToken, c.AuthorizationCode, c.FirstName, c.LastName, c.Language, c.Currency, c.DeviceId, c.Nonce, ct);
}
