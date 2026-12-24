using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WellSpent.Application.Abstractions;
using WellSpent.Application.AppAttest;
using WellSpent.Application.Common;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Auth;

public sealed class AuthService(
    IUserRepository users,
    IAppleAuthClient apple,
    ICryptoService crypto,
    IJwtService jwt,
    IRefreshTokenRepository refreshTokens,
    IOptions<AuthOptions> options,
    ILogger<AuthService> logger,
    IGoogleOAuthClient google,
    IPasswordHasher passwordHasher,
    AppAttestGate appAttest,
    IAuthRateLimiter rateLimiter,
    ICaptchaVerifier captcha,
    VerificationMailer mailer,
    PasswordResetMailer resetMailer)
{
    public async Task<SignInWithAppleResult> SignInWithApple(string identityToken, string authorizationCode, string firstName, // Apple supplies the name ONLY on the very first authorization, never again — written at creation time and never overwritten
    string lastName, string language, string rawCurrency, string deviceId, string? nonce, CancellationToken ct)
    {
        AppleIdentity identity;
        try
        {
            identity = await apple.VerifyIdentityTokenAsync(identityToken, nonce, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "auth.apple.verify_failed");
            throw new AppValidationException("invalid Apple identity token");
        }
        if (string.IsNullOrEmpty(identity.Email))
        {
            throw new AppValidationException("Apple identity token contained no email address");
        }

        Guid userId, oauthId;
        string userLang, userCurrency;
        var isNew = false;

        try
        {
            var oauthAcc = await users.GetOAuthAccountAsync(AuthConstants.OauthProviderApple, identity.Sub, ct);
            // Returning user — resolved by Apple's stable subject.
            var existing = await users.GetByIdAsync(oauthAcc.UserId, ct);
            if (!existing.CanSignIn())
            {
                throw new ForbiddenException("account is inactive");
            }
            userId = existing.Id;
            userLang = existing.Language;
            userCurrency = existing.Currency;
            oauthId = oauthAcc.Id;
        }
        catch (NotFoundException)
        {
            User user;
            try
            {
                user = await users.GetByEmailAsync(identity.Email, ct);
                if (!identity.EmailVerified)
                {
                    // Linking to a pre-existing account on the strength of an
                    // unverified email claim would let anyone who can mint
                    // such a claim take over that account. Creating a fresh
                    // account is safe; adopting someone else's is not.
                    logger.LogWarning("auth.apple.unverified_email_link_rejected apple_sub={AppleSub} email={Email}", identity.Sub, LogMask.Email(identity.Email));
                    throw new AppValidationException("Apple did not confirm this email address");
                }
                if (!user.CanSignIn())
                {
                    throw new ForbiddenException("account is inactive");
                }
            }
            catch (NotFoundException)
            {
                var lang = string.IsNullOrEmpty(language) ? "en" : language;
                var currency = string.IsNullOrEmpty(rawCurrency) ? "USD" : rawCurrency;
                user = await users.CreateAsync(new User
                {
                    Email = identity.Email,
                    FirstName = firstName,
                    LastName = lastName,
                    Language = lang,
                    Currency = currency,
                }, ct);
                isNew = true;
            }

            // Apple vouched for this address, so skip the email-verification
            // round trip — same reasoning as the Google path.
            await ReclaimUnverifiedAccountAsync(user, AuthConstants.OauthProviderApple, ct);
            await users.MarkVerifiedAsync(user.Id, ct);

            var created = await users.CreateOAuthAccountAsync(new OAuthAccount
            {
                UserId = user.Id,
                OauthName = AuthConstants.OauthProviderApple,
                AccountId = identity.Sub,
                AccountEmail = identity.Email,
            }, ct);

            userId = user.Id;
            userLang = user.Language;
            userCurrency = user.Currency;
            oauthId = created.Id;
        }

        await StoreAppleRefreshTokenAsync(oauthId, authorizationCode, ct);

        // No "remember me" control exists on either OAuth flow, so both issue
        // the long-lived session refresh token a user would get by ticking it
        // on the login form.
        var accessToken = jwt.GenerateToken(userId, AuthConstants.AccessTokenLifetime);
        var rawSessionRefreshToken = RefreshTokenGenerator.GenerateRaw();
        await refreshTokens.IssueAsync(userId, deviceId, RefreshTokenGenerator.Hash(rawSessionRefreshToken),
            (int)AuthConstants.RememberMeTokenLifetime.TotalSeconds, DateTime.UtcNow.Add(AuthConstants.RememberMeTokenLifetime), ct);
        logger.LogInformation("auth.apple.success user_id={UserId} device_id={DeviceId} is_new={IsNew}", userId, deviceId, isNew);

        await UserActivity.RecordLoginAsync(users, userId, logger, ct);
        return new SignInWithAppleResult(accessToken, (long)AuthConstants.AccessTokenLifetime.TotalSeconds, isNew, userLang, userCurrency, rawSessionRefreshToken);
    }

    public Task<string> GetGoogleAuthUrl(string state, string? codeChallenge, CancellationToken ct) =>
        Task.FromResult(google.GetAuthUrl(state, codeChallenge));

    public async Task<ExchangeGoogleCodeResult> ExchangeGoogleCode(string code, string redirectUri, // unused — mirrors the Go service method exactly, which receives but never reads it (the redirect URI is fixed at GoogleOAuth construction, not per-call)
    string language, string rawCurrency, string deviceId, string? codeVerifier, CancellationToken ct)
    {
        GoogleUserInfo info;
        try
        {
            info = await google.ExchangeCodeAsync(code, codeVerifier, ct);
        }
        catch (AppValidationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "auth.google.exchange_failed");
            throw new AppValidationException("invalid Google sign-in");
        }

        Guid userId;
        string userLang, userCurrency;
        var isNew = false;

        try
        {
            var oauthAcc = await users.GetOAuthAccountAsync(AuthConstants.OauthProviderGoogle, info.Sub, ct);
            // Returning user, resolved by Google's stable subject.
            var existing = await users.GetByIdAsync(oauthAcc.UserId, ct);
            if (!existing.CanSignIn())
            {
                logger.LogWarning("auth.google.inactive_account_rejected user_id={UserId} status={Status}", existing.Id, existing.Status);
                throw new ForbiddenException("account is inactive");
            }
            userId = existing.Id;
            userLang = existing.Language;
            userCurrency = existing.Currency;
        }
        catch (NotFoundException)
        {
            // Linking or creating by email is only safe on an address Google confirmed.
            if (!info.EmailVerified)
            {
                logger.LogWarning("auth.google.unverified_email_rejected google_sub={GoogleSub}", info.Sub);
                throw new AppValidationException("Google did not confirm this email address");
            }

            User? user = null;
            try
            {
                user = await users.GetByEmailAsync(info.Email, ct);
            }
            catch (NotFoundException)
            {
                // expected for a first-time user — created below
            }

            if (user is not null && !user.CanSignIn())
            {
                logger.LogWarning("auth.google.inactive_account_rejected user_id={UserId} status={Status}", user.Id, user.Status);
                throw new ForbiddenException("account is inactive");
            }

            if (user is not null)
            {
                // Existing email/password user linking Google for the first
                // time. Google proved ownership of this address — auto-verify.
                await ReclaimUnverifiedAccountAsync(user, AuthConstants.OauthProviderGoogle, ct);
                await users.MarkVerifiedAsync(user.Id, ct);
            }
            else
            {
                var lang = string.IsNullOrEmpty(language) ? "en" : language;
                var currency = string.IsNullOrEmpty(rawCurrency) ? "USD" : rawCurrency;
                user = await users.CreateAsync(new User
                {
                    Email = info.Email,
                    FirstName = info.GivenName,
                    LastName = info.FamilyName,
                    Language = lang,
                    Currency = currency,
                }, ct);
                // Google already proved ownership of this email — skip the
                // token/email verification flow entirely.
                await users.MarkVerifiedAsync(user.Id, ct);
                isNew = true;
            }

            userId = user.Id;
            userLang = user.Language;
            userCurrency = user.Currency;

            await users.CreateOAuthAccountAsync(new OAuthAccount
            {
                UserId = userId,
                OauthName = AuthConstants.OauthProviderGoogle,
                AccountId = info.Sub,
                AccountEmail = info.Email,
            }, ct);
        }

        // Google OAuth has no "remember me" UI — always issue the long-lived
        // refresh token a user gets from checking "remember me" on the form.
        var accessToken = jwt.GenerateToken(userId, AuthConstants.AccessTokenLifetime);
        var rawRefreshToken = RefreshTokenGenerator.GenerateRaw();
        await refreshTokens.IssueAsync(userId, deviceId, RefreshTokenGenerator.Hash(rawRefreshToken),
            (int)AuthConstants.RememberMeTokenLifetime.TotalSeconds, DateTime.UtcNow.Add(AuthConstants.RememberMeTokenLifetime), ct);
        logger.LogInformation("auth.google_exchange.success user_id={UserId} device_id={DeviceId} is_new={IsNew}", userId, deviceId, isNew);

        await UserActivity.RecordLoginAsync(users, userId, logger, ct);
        return new ExchangeGoogleCodeResult(accessToken, (long)AuthConstants.AccessTokenLifetime.TotalSeconds, isNew, userLang, userCurrency, rawRefreshToken);
    }

    // bcrypt of a throwaway string, computed once per process; the verify against it costs the same as a real one.
    private string? _dummyHash;

    private string DummyHash => _dummyHash ??= passwordHasher.Hash("not-a-real-password");

    public async Task<LoginResult> Login(string email, string password, bool rememberMe, string deviceId, string clientIp = "", AppAttestProof? rawAppAttest = null, string? appAttestUnavailable = null, CancellationToken ct = default)
    {
        var outcome = await appAttest.CheckAsync("login", email, rawAppAttest, appAttestUnavailable, ct);
        AuthRateLimits.Apply(rateLimiter, "login", clientIp, outcome == AppAttestOutcome.Attested || !appAttest.EnforcementEnabled);
        if (appAttest.EnforcementEnabled && outcome is AppAttestOutcome.Invalid or AppAttestOutcome.Missing)
        {
            throw new AppValidationException("couldn't verify this device");
        }

        Domain.Entities.User? user = null;
        try
        {
            user = await users.GetByEmailAsync(email, ct);
        }
        catch (NotFoundException)
        {
            // Falls through to the same failure as a wrong password, so the reply never says whether the email exists.
        }

        if (user is not null && await users.TakeLoginAttemptAsync(user.Id, DateTime.UtcNow, AuthConstants.LoginWindow, ct) > AuthConstants.LoginMaxAttempts)
        {
            logger.LogWarning("auth.login.throttled user_id={UserId} device_id={DeviceId}", user.Id, deviceId);
            throw new TooManyRequestsException("too many login attempts, try again later", AuthConstants.LoginWindow);
        }

        // Always one bcrypt verify, even for an unknown email or an OAuth-only account, so timing does not give them away either.
        var verified = passwordHasher.Verify(password ?? "", user?.HashedPassword ?? DummyHash);
        if (user?.HashedPassword is null || !verified)
        {
            logger.LogWarning("auth.login.failed user_id={UserId} device_id={DeviceId}", user?.Id, deviceId);
            throw new AppValidationException("invalid email or password");
        }

        if (!user.CanSignIn())
        {
            throw user.Status == "disabled"
                ? new ForbiddenException("account is deactivated — contact support to recover your account")
                : new ForbiddenException("account is inactive");
        }
        await users.ClearLoginAttemptsAsync(user.Id, ct);

        var refreshLifetime = rememberMe ? Auth.AuthConstants.RememberMeTokenLifetime : Auth.AuthConstants.DefaultTokenLifetime;
        var accessToken = jwt.GenerateToken(user.Id, Auth.AuthConstants.AccessTokenLifetime);
        var rawRefreshToken = RefreshTokenGenerator.GenerateRaw();
        await refreshTokens.IssueAsync(user.Id, deviceId, RefreshTokenGenerator.Hash(rawRefreshToken),
            (int)refreshLifetime.TotalSeconds, DateTime.UtcNow.Add(refreshLifetime), ct);
        logger.LogInformation("auth.login.success user_id={UserId} device_id={DeviceId} remember_me={RememberMe}", user.Id, deviceId, rememberMe);

        await UserActivity.RecordLoginAsync(users, user.Id, logger, ct);
        return new LoginResult(accessToken, (long)Auth.AuthConstants.AccessTokenLifetime.TotalSeconds, user.Language, user.Currency, rawRefreshToken);
    }

    public async Task Logout(string refreshToken, CancellationToken ct)
    {
        var hash = RefreshTokenGenerator.Hash(refreshToken);
        var row = await refreshTokens.GetByHashAsync(hash, ct);
        if (row is null)
        {
            logger.LogInformation("auth.logout.unknown_token");
            return;
        }

        await refreshTokens.RevokeAsync(row.Id, ct);
        logger.LogInformation("auth.logout.revoked user_id={UserId} device_id={DeviceId}", row.UserId, row.DeviceId);
    }

    public async Task<RefreshTokenResult> RefreshToken(string refreshToken, string deviceId, CancellationToken ct)
    {
        var hash = RefreshTokenGenerator.Hash(refreshToken);
        var row = await refreshTokens.GetByHashAsync(hash, ct);

        // Device mismatch fails exactly like "not found" — doesn't confirm the token exists.
        if (row is null || row.DeviceId != deviceId)
        {
            logger.LogWarning("auth.refresh.unknown_token device_id={DeviceId}", deviceId);
            throw new UnauthorizedException("invalid refresh token");
        }

        if (row.RevokedAt is not null)
        {
            // The real payoff of rotation: a replayed, already-rotated token means theft.
            logger.LogWarning("auth.refresh.reuse_detected user_id={UserId} device_id={DeviceId}", row.UserId, row.DeviceId);
            await refreshTokens.RevokeAllForUserAsync(row.UserId, ct);
            throw new UnauthorizedException("invalid refresh token");
        }

        if (row.ExpiresAt <= DateTime.UtcNow)
        {
            logger.LogInformation("auth.refresh.expired user_id={UserId} device_id={DeviceId}", row.UserId, row.DeviceId);
            throw new UnauthorizedException("invalid refresh token");
        }

        if (row.SessionStartedAt + AuthConstants.SessionMaxAge <= DateTime.UtcNow)
        {
            logger.LogInformation("auth.refresh.session_too_old user_id={UserId} device_id={DeviceId} started_at={StartedAt:o}", row.UserId, row.DeviceId, row.SessionStartedAt);
            await refreshTokens.RevokeAsync(row.Id, ct);
            throw new UnauthorizedException("invalid refresh token");
        }

        // A disabled or blocked account must not keep a session alive by rotating.
        Domain.Entities.User owner;
        try
        {
            owner = await users.GetByIdAsync(row.UserId, ct);
        }
        catch (NotFoundException)
        {
            logger.LogWarning("auth.refresh.user_missing user_id={UserId}", row.UserId);
            throw new UnauthorizedException("invalid refresh token");
        }
        if (!owner.CanSignIn())
        {
            logger.LogWarning("auth.refresh.inactive_account user_id={UserId} device_id={DeviceId} status={Status}", row.UserId, row.DeviceId, owner.Status);
            await refreshTokens.RevokeAllForUserAsync(row.UserId, ct);
            throw new UnauthorizedException("invalid refresh token");
        }

        await refreshTokens.RevokeAsync(row.Id, ct);
        var rawRefreshToken = RefreshTokenGenerator.GenerateRaw();
        var expiresAt = DateTime.UtcNow.AddSeconds(row.LifetimeSeconds);
        await refreshTokens.IssueAsync(row.UserId, row.DeviceId, RefreshTokenGenerator.Hash(rawRefreshToken), row.LifetimeSeconds, expiresAt, ct, row.SessionStartedAt);

        var accessToken = jwt.GenerateToken(row.UserId, AuthConstants.AccessTokenLifetime);
        logger.LogInformation("auth.refresh.rotated user_id={UserId} device_id={DeviceId}", row.UserId, row.DeviceId);

        await UserActivity.RecordActivityAsync(users, row.UserId, logger, ct);
        return new RefreshTokenResult(accessToken, (long)AuthConstants.AccessTokenLifetime.TotalSeconds, rawRefreshToken);
    }

    public async Task<RegisterResult> Register(string rawEmail, string password, string firstName, string lastName, string countryCode, string stateCode, string language, string rawCurrency, string captchaToken, string deviceId, string clientIp = "", AppAttestProof? rawAppAttest = null, string? appAttestUnavailable = null, CancellationToken ct = default)
    {
        var email = EmailValidator.NormalizeAndValidate(rawEmail);
        PasswordValidator.Validate(password);

        var outcome = await appAttest.CheckAsync("register", email, rawAppAttest, appAttestUnavailable, ct);
        AuthRateLimits.Apply(rateLimiter, "register", clientIp, outcome == AppAttestOutcome.Attested || !appAttest.EnforcementEnabled);
        if (outcome == AppAttestOutcome.Invalid && appAttest.EnforcementEnabled)
        {
            throw new AppValidationException("couldn't verify this device");
        }

        // A device App Attest vouches for (or one that can't attest) skips the captcha; anything else needs it.
        var deviceVouched = outcome is AppAttestOutcome.Attested or AppAttestOutcome.Unavailable;
        if (!deviceVouched && !options.Value.CaptchaEnforcementEnabled && appAttest.EnforcementEnabled)
        {
            throw new AppValidationException("couldn't verify this device");
        }

        // "Couldn't verify" and "verification failed" are treated the same: failing open on a captcha outage would defeat it.
        if (!deviceVouched && options.Value.CaptchaEnforcementEnabled)
        {
            bool verified;
            try
            {
                verified = await captcha.VerifyAsync(captchaToken, "", ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "auth.register.captcha_verify_error");
                verified = false;
            }
            if (!verified)
            {
                throw new AppValidationException("captcha verification failed");
            }
        }

        try
        {
            await users.GetByEmailAsync(email, ct);
            throw new DuplicateException("user", "email", email);
        }
        catch (NotFoundException)
        {
            // expected — fall through to create
        }

        var hashed = passwordHasher.Hash(password);
        var lang = string.IsNullOrEmpty(language) ? "en" : language;
        var currency = string.IsNullOrEmpty(rawCurrency) ? "USD" : rawCurrency;

        var user = await users.CreateAsync(new User
        {
            Email = email,
            HashedPassword = hashed,
            FirstName = firstName,
            LastName = lastName,
            CountryCode = string.IsNullOrEmpty(countryCode) ? null : countryCode,
            StateCode = string.IsNullOrEmpty(stateCode) ? null : stateCode,
            Language = lang,
            Currency = currency,
            Attested = outcome == AppAttestOutcome.Attested,
        }, ct);

        // Best-effort — the account is already created; a failed send just
        // means the user falls back to "resend verification email" later.
        try
        {
            await mailer.SendAsync(user, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "auth.verification_email.failed user_id={UserId} to={To}", user.Id, LogMask.Email(user.Email));
        }

        var accessToken = jwt.GenerateToken(user.Id, AuthConstants.AccessTokenLifetime);
        var rawRefreshToken = RefreshTokenGenerator.GenerateRaw();
        await refreshTokens.IssueAsync(user.Id, deviceId, RefreshTokenGenerator.Hash(rawRefreshToken),
            (int)AuthConstants.DefaultTokenLifetime.TotalSeconds, DateTime.UtcNow.Add(AuthConstants.DefaultTokenLifetime), ct);
        logger.LogInformation("auth.register.success user_id={UserId} device_id={DeviceId} app_attest={Outcome}", user.Id, deviceId, outcome);

        await UserActivity.RecordLoginAsync(users, user.Id, logger, ct);
        return new RegisterResult(accessToken, (long)AuthConstants.AccessTokenLifetime.TotalSeconds, rawRefreshToken);
    }

    public async Task ResendVerificationEmail(string rawEmail, string clientIp, CancellationToken ct)
    {
        var email = rawEmail.Trim().ToLowerInvariant();
        AuthRateLimits.ApplyResend(rateLimiter, clientIp, email);

        Domain.Entities.User user;
        try
        {
            user = await users.GetByEmailAsync(email, ct);
        }
        catch (NotFoundException)
        {
            return;
        }

        if (user.IsVerified)
        {
            return;
        }

        if (user.EmailVerificationLastSentAt is not null &&
            DateTime.UtcNow - user.EmailVerificationLastSentAt < Auth.AuthConstants.VerificationResendCooldown)
        {
            logger.LogInformation("auth.resend_verification.cooldown user_id={UserId}", user.Id);
            throw new AppValidationException("please wait before requesting another verification email");
        }

        await mailer.SendAsync(user, ct);
    }

    /// <summary>Emails a 6-digit reset code. Answers the same for unknown, OAuth-only and inactive accounts so it cannot be used to probe for them.</summary>
    public async Task ForgotPassword(string rawEmail, string clientIp, CancellationToken ct)
    {
        var email = rawEmail.Trim().ToLowerInvariant();
        AuthRateLimits.ApplyPasswordReset(rateLimiter, "forgot", clientIp, email);

        Domain.Entities.User user;
        try
        {
            user = await users.GetByEmailAsync(email, ct);
        }
        catch (NotFoundException)
        {
            return;
        }

        if (user.HashedPassword is null || !user.CanSignIn())
        {
            logger.LogInformation("auth.forgot_password.skipped user_id={UserId} has_password={HasPassword} can_sign_in={CanSignIn}", user.Id, user.HashedPassword is not null, user.CanSignIn());
            return;
        }

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        var now = DateTime.UtcNow;
        var stored = await users.SetPasswordResetCodeAsync(
            user.Id, HashResetCode(user.Id, code), now.Add(AuthConstants.PasswordResetCodeLifetime), now, now - AuthConstants.PasswordResetResendCooldown, ct);
        if (!stored)
        {
            logger.LogInformation("auth.forgot_password.cooldown user_id={UserId}", user.Id);
            throw new AppValidationException("please wait before requesting another code");
        }

        await resetMailer.SendAsync(user, code, ct);
    }

    /// <summary>Replaces the password if the emailed code is right. Every failure looks the same to the caller; success signs out all devices.</summary>
    public async Task ResetPassword(string rawEmail, string code, string newPassword, string clientIp, CancellationToken ct)
    {
        var email = rawEmail.Trim().ToLowerInvariant();
        AuthRateLimits.ApplyPasswordReset(rateLimiter, "reset", clientIp, email);
        PasswordValidator.Validate(newPassword);

        Domain.Entities.User user;
        try
        {
            user = await users.GetByEmailAsync(email, ct);
        }
        catch (NotFoundException)
        {
            throw new AppValidationException("invalid or expired code");
        }

        var storedHash = await users.TakePasswordResetAttemptAsync(user.Id, DateTime.UtcNow, AuthConstants.PasswordResetMaxAttempts, ct);
        if (storedHash is null || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(storedHash), Encoding.UTF8.GetBytes(HashResetCode(user.Id, code.Trim()))))
        {
            logger.LogWarning("auth.reset_password.rejected user_id={UserId} had_live_code={HadLiveCode}", user.Id, storedHash is not null);
            throw new AppValidationException("invalid or expired code");
        }

        await users.CompletePasswordResetAsync(user.Id, passwordHasher.Hash(newPassword), ct);
        await refreshTokens.RevokeAllForUserAsync(user.Id, ct);
        logger.LogInformation("auth.reset_password.success user_id={UserId}", user.Id);
    }

    // Salted with the user id so the same code hashes differently per account.
    private static string HashResetCode(Guid userId, string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}:{code}")));

    public async Task VerifyEmail(string rawToken, CancellationToken ct)
    {
        if (!Guid.TryParse(rawToken, out var token))
        {
            throw new AppValidationException("invalid or expired verification token");
        }

        Domain.Entities.User user;
        try
        {
            user = await users.GetByVerificationTokenAsync(token, ct);
        }
        catch (NotFoundException)
        {
            throw new AppValidationException("invalid or expired verification token");
        }

        if (user.EmailVerificationExpiresAt is null || user.EmailVerificationExpiresAt < DateTime.UtcNow)
        {
            throw new AppValidationException("invalid or expired verification token");
        }

        await users.MarkVerifiedAsync(user.Id, ct);
    }

    

    // An unverified account's password belongs to whoever registered it, who may not own the address.
    // A verified OAuth identity claiming that address takes the account over: drop their credentials first (#152).
    private async Task ReclaimUnverifiedAccountAsync(User user, string provider, CancellationToken ct)
    {
        if (user.IsVerified || user.HashedPassword is null)
        {
            return;
        }

        await users.ClearPasswordAsync(user.Id, ct);
        await refreshTokens.RevokeAllForUserAsync(user.Id, ct);
        logger.LogWarning("auth.oauth.unverified_account_reclaimed user_id={UserId} provider={Provider}", user.Id, provider);
    }

    // Exchanges the one-time authorization code for a refresh token and
    // persists it encrypted, so the account can be revoked with Apple on
    // deletion. Deliberately best-effort and never throws: failing a sign-in
    // because Apple's token endpoint was briefly unavailable is far worse
    // than a missing revocation token, and the next sign-in supplies a fresh
    // code to retry with.
    private async Task StoreAppleRefreshTokenAsync(Guid oauthAccountId, string authorizationCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(authorizationCode))
        {
            return;
        }

        string refreshToken;
        try
        {
            refreshToken = await apple.ExchangeCodeAsync(authorizationCode, ct);
        }
        catch (AppleKeyNotConfiguredException)
        {
            logger.LogWarning("auth.apple.exchange_skipped: APPLE_KEY_ID/APPLE_PRIVATE_KEY unset, account cannot be revoked with Apple on deletion");
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "auth.apple.exchange_failed");
            return;
        }

        if (string.IsNullOrEmpty(options.Value.EncryptionKey))
        {
            logger.LogError("auth.apple.refresh_token_not_stored: ENCRYPTION_KEY unset");
            return;
        }

        string encrypted;
        try
        {
            encrypted = crypto.Encrypt(refreshToken, options.Value.EncryptionKey);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "auth.apple.encrypt_refresh_token_failed");
            return;
        }

        try
        {
            await users.UpdateOAuthAccountRefreshTokenAsync(oauthAccountId, encrypted, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "auth.apple.store_refresh_token_failed");
        }
    }
}

/// <summary>SessionRefreshToken is our own device-scoped session token — unrelated to Apple's own OAuth refresh token handled by StoreAppleRefreshTokenAsync below.</summary>
public sealed record SignInWithAppleResult(string AccessToken, long ExpiresIn, bool IsNewUser, string Language, string Currency, string SessionRefreshToken);

/// <summary>
/// Resolves a native Sign in with Apple credential to a session. Account
/// resolution mirrors ExchangeGoogleCodeCommandHandler: look the user up by
/// the provider's stable subject first, fall back to matching an existing
/// account by email, and only create a new user when neither hits — the
/// email fallback is what makes "already signed up with Google, same
/// address" land on the existing account instead of a duplicate.
/// </summary>

public sealed record ExchangeGoogleCodeResult(string AccessToken, long ExpiresIn, bool IsNewUser, string Language, string Currency, string RefreshToken);

public sealed record LoginResult(string AccessToken, long ExpiresIn, string Language, string Currency, string RefreshToken);

/// <summary>Always succeeds — revokes the matching row if one is found, no-ops otherwise.</summary>

public sealed record RefreshTokenResult(string AccessToken, long ExpiresIn, string RefreshToken);

/// <summary>
/// Rotates on every call: issues a new access + refresh token and revokes the
/// one just presented. Reuse of an already-revoked token is treated as theft
/// — every other active refresh token for that user is revoked too.
/// </summary>

public sealed record RegisterResult(string AccessToken, long ExpiresIn, string RefreshToken);

/// <summary>
/// Re-mints and re-sends a verification token. Always succeeds for unknown or
/// already-verified emails (no error) to avoid leaking account existence —
/// only a too-soon repeat request for a real, unverified account is rejected.
/// Rate limits (per IP and per address) apply first and regardless of whether the account exists.
/// </summary>

/// <summary>
/// Redeems a verification token minted by VerificationMailer. Errors are
/// deliberately generic (mirrors Login's invalid-credentials message) so a
/// caller can't distinguish "wrong token" from "expired token" from "never
/// existed".
/// </summary>
