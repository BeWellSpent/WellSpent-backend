using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WellSpent.Application.Abstractions;
using WellSpent.Application.AppAttest;
using WellSpent.Application.Auth;
using WellSpent.Application.Common;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Users;

public sealed class UserService(
    IUserRepository users,
    VerificationMailer mailer,
    IRefreshTokenRepository refreshTokens,
    ILogger<UserService> logger,
    IPasswordHasher passwordHasher,
    IAppleAuthClient apple,
    ICryptoService crypto,
    IOptions<AuthOptions> options,
    IGoogleOAuthClient google,
    IAuthRateLimiter rateLimiter)
{
    // Sensitive actions re-check the caller per user: a stolen access token must not be able to guess a password.
    private const int ProofAttemptsPerWindow = 5;
    private static readonly TimeSpan ProofWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Replaces the account's address and re-opens verification for the new one.
    /// Needs the current password: the unverified new address would otherwise let
    /// a stolen access token hand the account to whoever signs in with it via OAuth (#153).
    /// </summary>
    public async Task<UserDto> ChangeEmail(Guid userId, string newEmail, string currentPassword, CancellationToken ct)
    {
        var email = EmailValidator.NormalizeAndValidate(newEmail);

        var current = await users.GetByIdAsync(userId, ct);
        // Before the duplicate checks below, so a wrong password never reveals which addresses are taken.
        await VerifyOwnershipAsync(current, new OwnershipProof(currentPassword, null, null), "change_email", ct);

        if (current.Email == email)
        {
            // Silently succeeding here would be worse than it looks: the
            // caller is a user staring at a verification wall, and "saved"
            // with nothing arriving reads as the feature being broken.
            throw new AppValidationException("that is already your email address");
        }

        try
        {
            var existing = await users.GetByEmailAsync(email, ct);
            if (existing.Id != userId)
            {
                throw new DuplicateException("user", "email", email);
            }
        }
        catch (NotFoundException)
        {
            // expected — address is free
        }

        var updated = await users.UpdateEmailAsync(userId, email, ct);

        // Best-effort, matching Register: the address is already changed,
        // and the user can fall back to "resend verification email", which
        // now goes to the corrected address.
        try
        {
            await mailer.SendAsync(updated, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "user.change_email.verification_email_failed user_id={UserId} to={To}", updated.Id, LogMask.Email(updated.Email));
        }

        // A stolen refresh token must not survive the one remediation step a compromised user is likely to take.
        await refreshTokens.RevokeAllForUserAsync(userId, ct);
        logger.LogInformation("user.change_email.refresh_tokens_revoked user_id={UserId}", userId);

        return await ToDtoAsync(updated, ct);
    }

    public async Task ChangePassword(Guid userId, string currentPassword, string newPassword, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(userId, ct);
        if (user.HashedPassword is null)
        {
            throw new AppValidationException("account uses OAuth login only");
        }
        if (!passwordHasher.Verify(currentPassword, user.HashedPassword))
        {
            throw new AppValidationException("current password is incorrect");
        }

        var hashed = passwordHasher.Hash(newPassword);
        await users.UpdatePasswordAsync(userId, hashed, ct);

        // A stolen refresh token must not survive the one remediation step a compromised user is likely to take.
        await refreshTokens.RevokeAllForUserAsync(userId, ct);
        logger.LogInformation("user.change_password.refresh_tokens_revoked user_id={UserId}", userId);
    }

    public async Task DeleteMe(Guid userId, OwnershipProof proof, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(userId, ct);
        await VerifyOwnershipAsync(user, proof, "delete", ct);

        await RevokeAppleTokensAsync(userId, ct);
        await users.SoftDeleteAsync(userId, ct);

        // A stolen refresh token must not survive account deletion either.
        await refreshTokens.RevokeAllForUserAsync(userId, ct);
        logger.LogInformation("user.delete.refresh_tokens_revoked user_id={UserId}", userId);
    }

    public async Task<UserDto> GetMe(Guid userId, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(userId, ct);
        return await ToDtoAsync(user, ct);
    }

    /// <summary>
    /// Full-replace semantics, mirroring the Go handler exactly: FirstName/
    /// LastName/CountryCode/StateCode are cleared to NULL when sent empty (not
    /// left unchanged), while FilingStatus/TaxPaymentFrequency/Language/Currency
    /// are always written as given, even "" or 0 — this is a full profile
    /// replace, not a partial patch.
    /// </summary>
    public async Task<UserDto> UpdateMe(Guid userId, string firstName, string lastName, string countryCode, string stateCode, int filingStatus, int taxPaymentFrequency, string language, string currency, CancellationToken ct)
    {
        var updated = await users.UpdateAsync(
            userId,
            firstName: string.IsNullOrEmpty(firstName) ? null : firstName,
            lastName: string.IsNullOrEmpty(lastName) ? null : lastName,
            countryCode: string.IsNullOrEmpty(countryCode) ? null : countryCode,
            stateCode: string.IsNullOrEmpty(stateCode) ? null : stateCode,
            filingStatus: filingStatus.ToString(),
            taxPaymentFrequency: taxPaymentFrequency,
            language: language,
            currency: currency,
            ct);

        return await ToDtoAsync(updated, ct);
    }

    // The linked providers are only needed by an account with no password (to pick how it confirms a deletion), so password accounts skip the query.
    private async Task<UserDto> ToDtoAsync(Domain.Entities.User user, CancellationToken ct)
    {
        if (user.HashedPassword is not null)
        {
            return user.ToDto();
        }
        var accounts = await users.ListOAuthAccountsByUserAsync(user.Id, ct) ?? [];
        return user.ToDto(accounts.Select(a => a.OauthName).Distinct().Order().ToArray());
    }

    // Proves the caller is the account's owner, not only the holder of an access token: the password,
    // or a fresh sign-in with the Apple/Google identity already linked to this account.
    private async Task VerifyOwnershipAsync(Domain.Entities.User user, OwnershipProof proof, string action, CancellationToken ct)
    {
        rateLimiter.Hit($"ownership:{action}", user.Id.ToString(), ProofAttemptsPerWindow, ProofWindow);

        string method;
        bool ok;
        if (!string.IsNullOrEmpty(proof.CurrentPassword))
        {
            method = "password";
            if (user.HashedPassword is null)
            {
                logger.LogWarning("user.ownership.rejected user_id={UserId} action={Action} method={Method} reason=no_password", user.Id, action, method);
                throw new AppValidationException("account uses OAuth login only");
            }
            ok = passwordHasher.Verify(proof.CurrentPassword, user.HashedPassword);
        }
        else if (!string.IsNullOrEmpty(proof.AppleIdentityToken))
        {
            method = AuthConstants.OauthProviderApple;
            string sub;
            try
            {
                sub = (await apple.VerifyIdentityTokenAsync(proof.AppleIdentityToken, proof.AppleNonce, ct)).Sub;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "user.ownership.apple_verify_failed user_id={UserId} action={Action}", user.Id, action);
                throw new AppValidationException("invalid Apple identity token");
            }
            ok = await IsLinkedAsync(user.Id, method, sub, ct);
        }
        else if (!string.IsNullOrEmpty(proof.GoogleCode))
        {
            method = AuthConstants.OauthProviderGoogle;
            string sub;
            try
            {
                sub = (await google.ExchangeCodeAsync(proof.GoogleCode, proof.GoogleCodeVerifier, ct)).Sub;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "user.ownership.google_exchange_failed user_id={UserId} action={Action}", user.Id, action);
                throw new AppValidationException("invalid Google sign-in");
            }
            ok = await IsLinkedAsync(user.Id, method, sub, ct);
        }
        else
        {
            throw new AppValidationException("proof of ownership is required");
        }

        if (!ok)
        {
            logger.LogWarning("user.ownership.rejected user_id={UserId} action={Action} method={Method} reason=mismatch", user.Id, action, method);
            throw new AppValidationException(method == "password" ? "current password is incorrect" : "this sign-in does not belong to your account");
        }
        logger.LogInformation("user.ownership.verified user_id={UserId} action={Action} method={Method}", user.Id, action, method);
    }

    private async Task<bool> IsLinkedAsync(Guid userId, string provider, string sub, CancellationToken ct) =>
        (await users.ListOAuthAccountsByUserAsync(userId, ct)).Any(a => a.OauthName == provider && a.AccountId == sub);

    // Tells Apple to invalidate the user's credentials for this app, which
    // App Store Review 5.1.1(v) requires of any app offering Sign in with
    // Apple. Every failure is logged and swallowed: a user who asked to
    // delete their account must end up deleted regardless of whether Apple's
    // endpoint was reachable.
    private async Task RevokeAppleTokensAsync(Guid userId, CancellationToken ct)
    {
        List<Domain.Entities.OAuthAccount> accounts;
        try
        {
            accounts = await users.ListOAuthAccountsByUserAsync(userId, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "user.delete.list_oauth_accounts_failed user_id={UserId}", userId);
            return;
        }

        foreach (var acc in accounts)
        {
            if (acc.OauthName != AuthConstants.OauthProviderApple || string.IsNullOrEmpty(acc.RefreshToken))
            {
                continue;
            }
            if (string.IsNullOrEmpty(options.Value.EncryptionKey))
            {
                logger.LogError("user.delete.apple_revoke_skipped: ENCRYPTION_KEY unset user_id={UserId}", userId);
                return;
            }

            string refreshToken;
            try
            {
                refreshToken = crypto.Decrypt(acc.RefreshToken, options.Value.EncryptionKey);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "user.delete.apple_refresh_token_decrypt_failed user_id={UserId}", userId);
                continue;
            }

            try
            {
                await apple.RevokeRefreshTokenAsync(refreshToken, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "user.delete.apple_revoke_failed user_id={UserId}", userId);
                continue;
            }

            logger.LogInformation("user.delete.apple_revoked user_id={UserId}", userId);
        }
    }
}
