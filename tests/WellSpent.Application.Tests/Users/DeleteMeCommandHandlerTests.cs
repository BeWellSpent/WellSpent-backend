using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.AppAttest;
using WellSpent.Application.Configuration;
using WellSpent.Application.Users;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Users;

public sealed class DeleteMeCommandHandlerTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IAppleAuthClient _apple = Substitute.For<IAppleAuthClient>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();

    private readonly IPasswordHasher _hasher = Substitute.For<IPasswordHasher>();
    private readonly IGoogleOAuthClient _google = Substitute.For<IGoogleOAuthClient>();
    private readonly IAuthRateLimiter _limiter = Substitute.For<IAuthRateLimiter>();
    private static readonly OwnershipProof Password = new("pw", null, null);

    public DeleteMeCommandHandlerTests() => _hasher.Verify("pw", "hash").Returns(true);

    private UserService CreateHandler(string encryptionKey = "hex-key") =>
        new(_users, null!, _refreshTokens, NullLogger<UserService>.Instance, _hasher, _apple, _crypto, Options.Create(new AuthOptions { EncryptionKey = encryptionKey }), _google, _limiter);

    private Guid GivenUser(string? hash = "hash", params OAuthAccount[] linked)
    {
        var id = Guid.NewGuid();
        _users.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(new User { Id = id, Email = "a@example.com", HashedPassword = hash });
        _users.ListOAuthAccountsByUserAsync(id, Arg.Any<CancellationToken>()).Returns(linked.ToList());
        return id;
    }

    [Fact]
    public async Task NoOAuthAccounts_StillSoftDeletes()
    {
        var userId = GivenUser();
        _users.ListOAuthAccountsByUserAsync(userId, Arg.Any<CancellationToken>()).Returns([]);

        await CreateHandler().DeleteMe(userId, Password, CancellationToken.None);

        await _users.Received(1).SoftDeleteAsync(userId, Arg.Any<CancellationToken>());
        await _apple.DidNotReceive().RevokeRefreshTokenAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Success_RevokesAllRefreshTokensForUser()
    {
        var userId = GivenUser();
        _users.ListOAuthAccountsByUserAsync(userId, Arg.Any<CancellationToken>()).Returns([]);

        await CreateHandler().DeleteMe(userId, Password, CancellationToken.None);

        await _refreshTokens.Received(1).RevokeAllForUserAsync(userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AppleAccountWithRefreshToken_DecryptsAndRevokes()
    {
        var userId = GivenUser();
        _users.ListOAuthAccountsByUserAsync(userId, Arg.Any<CancellationToken>())
            .Returns([new OAuthAccount { Id = Guid.NewGuid(), UserId = userId, OauthName = "apple", AccountId = "sub", AccountEmail = "a@example.com", RefreshToken = "encrypted" }]);
        _crypto.Decrypt("encrypted", "hex-key").Returns("plain-refresh-token");

        await CreateHandler().DeleteMe(userId, Password, CancellationToken.None);

        await _apple.Received(1).RevokeRefreshTokenAsync("plain-refresh-token", Arg.Any<CancellationToken>());
        await _users.Received(1).SoftDeleteAsync(userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GoogleAccount_NeverAttemptsAppleRevocation()
    {
        var userId = GivenUser();
        _users.ListOAuthAccountsByUserAsync(userId, Arg.Any<CancellationToken>())
            .Returns([new OAuthAccount { Id = Guid.NewGuid(), UserId = userId, OauthName = "google", AccountId = "sub", AccountEmail = "a@example.com", RefreshToken = null }]);

        await CreateHandler().DeleteMe(userId, Password, CancellationToken.None);

        await _apple.DidNotReceive().RevokeRefreshTokenAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _users.Received(1).SoftDeleteAsync(userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeFailure_IsSwallowed_StillSoftDeletes()
    {
        var userId = GivenUser();
        _users.ListOAuthAccountsByUserAsync(userId, Arg.Any<CancellationToken>())
            .Returns([new OAuthAccount { Id = Guid.NewGuid(), UserId = userId, OauthName = "apple", AccountId = "sub", AccountEmail = "a@example.com", RefreshToken = "encrypted" }]);
        _crypto.Decrypt("encrypted", "hex-key").Returns("plain-refresh-token");
        _apple.RevokeRefreshTokenAsync("plain-refresh-token", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new HttpRequestException("apple unreachable")));

        await CreateHandler().DeleteMe(userId, Password, CancellationToken.None);

        await _users.Received(1).SoftDeleteAsync(userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoEncryptionKeyConfigured_SkipsRevocation_StillSoftDeletes()
    {
        var userId = GivenUser();
        _users.ListOAuthAccountsByUserAsync(userId, Arg.Any<CancellationToken>())
            .Returns([new OAuthAccount { Id = Guid.NewGuid(), UserId = userId, OauthName = "apple", AccountId = "sub", AccountEmail = "a@example.com", RefreshToken = "encrypted" }]);

        await CreateHandler(encryptionKey: "").DeleteMe(userId, Password, CancellationToken.None);

        await _apple.DidNotReceive().RevokeRefreshTokenAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _users.Received(1).SoftDeleteAsync(userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WrongPassword_Throws_AndDeletesNothing()
    {
        var userId = GivenUser();

        await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().DeleteMe(userId, new OwnershipProof("wrong", null, null), CancellationToken.None));

        await _users.DidNotReceive().SoftDeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _apple.DidNotReceive().RevokeRefreshTokenAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoProofAtAll_Throws()
    {
        var userId = GivenUser();

        await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().DeleteMe(userId, new OwnershipProof(null, null, null), CancellationToken.None));

        await _users.DidNotReceive().SoftDeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PasswordProof_OnAnAccountWithoutPassword_Throws()
    {
        var userId = GivenUser(hash: null);

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().DeleteMe(userId, Password, CancellationToken.None));

        await _users.DidNotReceive().SoftDeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AppleSignIn_ForTheLinkedAccount_Deletes()
    {
        var userId = GivenUser(null, new OAuthAccount { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), OauthName = "apple", AccountId = "apple-sub", AccountEmail = "a@example.com" });
        _apple.VerifyIdentityTokenAsync("fresh-token", Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new AppleIdentity("apple-sub", "a@example.com", true, false));

        await CreateHandler().DeleteMe(userId, new OwnershipProof(null, "fresh-token", null), CancellationToken.None);

        await _users.Received(1).SoftDeleteAsync(userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReAuth_PassesTheNonceAndTheCodeVerifierThrough()
    {
        var apple = GivenUser(null, new OAuthAccount { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), OauthName = "apple", AccountId = "apple-sub", AccountEmail = "a@example.com" });
        _apple.VerifyIdentityTokenAsync("fresh-token", "n", Arg.Any<CancellationToken>()).Returns(new AppleIdentity("apple-sub", "a@example.com", true, false));
        await CreateHandler().DeleteMe(apple, new OwnershipProof(null, "fresh-token", null, AppleNonce: "n"), CancellationToken.None);
        await _users.Received(1).SoftDeleteAsync(apple, Arg.Any<CancellationToken>());

        var google = GivenUser(null, new OAuthAccount { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), OauthName = "google", AccountId = "g-sub", AccountEmail = "a@example.com" });
        _google.ExchangeCodeAsync("code", "v", Arg.Any<CancellationToken>()).Returns(new GoogleUserInfo("g-sub", "a@example.com", "A", "B", true));
        await CreateHandler().DeleteMe(google, new OwnershipProof(null, null, "code", GoogleCodeVerifier: "v"), CancellationToken.None);
        await _users.Received(1).SoftDeleteAsync(google, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AppleSignIn_ForSomeoneElsesAccount_Throws()
    {
        var userId = GivenUser(null, new OAuthAccount { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), OauthName = "apple", AccountId = "apple-sub", AccountEmail = "a@example.com" });
        _apple.VerifyIdentityTokenAsync("other-token", Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new AppleIdentity("someone-else", "b@example.com", true, false));

        await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().DeleteMe(userId, new OwnershipProof(null, "other-token", null), CancellationToken.None));

        await _users.DidNotReceive().SoftDeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AppleTokenThatFailsVerification_Throws()
    {
        var userId = GivenUser(null);
        _apple.VerifyIdentityTokenAsync("bad", Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<AppleIdentity>(new InvalidOperationException("bad signature")));

        await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().DeleteMe(userId, new OwnershipProof(null, "bad", null), CancellationToken.None));

        await _users.DidNotReceive().SoftDeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GoogleSignIn_ForTheLinkedAccount_Deletes()
    {
        var userId = GivenUser(null, new OAuthAccount { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), OauthName = "google", AccountId = "g-sub", AccountEmail = "a@example.com" });
        _google.ExchangeCodeAsync("code", Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new GoogleUserInfo("g-sub", "a@example.com", "A", "B", true));

        await CreateHandler().DeleteMe(userId, new OwnershipProof(null, null, "code"), CancellationToken.None);

        await _users.Received(1).SoftDeleteAsync(userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GoogleSignIn_ForAnotherAccount_Throws()
    {
        var userId = GivenUser(null, new OAuthAccount { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), OauthName = "google", AccountId = "g-sub", AccountEmail = "a@example.com" });
        _google.ExchangeCodeAsync("code", Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new GoogleUserInfo("other", "b@example.com", "A", "B", true));

        await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().DeleteMe(userId, new OwnershipProof(null, null, "code"), CancellationToken.None));

        await _users.DidNotReceive().SoftDeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OverTheAttemptLimit_Throws_AndDeletesNothing()
    {
        var userId = GivenUser();
        _limiter.When(l => l.Hit(Arg.Any<string>(), userId.ToString(), Arg.Any<int>(), Arg.Any<TimeSpan>()))
            .Do(_ => throw new TooManyRequestsException("slow down", TimeSpan.FromMinutes(5)));

        await Assert.ThrowsAsync<TooManyRequestsException>(() => CreateHandler().DeleteMe(userId, Password, CancellationToken.None));

        _hasher.DidNotReceive().Verify(Arg.Any<string>(), Arg.Any<string>());
        await _users.DidNotReceive().SoftDeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }
}
