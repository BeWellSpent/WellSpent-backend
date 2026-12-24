using WellSpent.Domain.Entities;

namespace WellSpent.Domain.Abstractions;

/// <summary>
/// Mirrors Go's internal/repository.UserRepository. Lookups throw
/// <see cref="Exceptions.NotFoundException"/> rather than returning null —
/// several callers (Google/Apple sign-in) specifically distinguish "not
/// found, create one" from any other failure, the same way the Go service
/// layer does via <c>errors.As</c> against <c>apperr.NotFoundError</c>.
/// </summary>
public interface IUserRepository
{
    Task<User> GetByIdAsync(Guid id, CancellationToken ct);
    Task<User> GetByEmailAsync(string email, CancellationToken ct);
    Task<User> CreateAsync(User user, CancellationToken ct);

    /// <summary>
    /// Full-replace profile update (mirrors the Go UpdateUser SQL, which sets
    /// all eight columns unconditionally) — a null/cleared value is written as
    /// NULL, not skipped. Scoped to exactly these columns; email, password,
    /// and every other field are untouched regardless of what the caller's
    /// own in-memory User looks like.
    /// </summary>
    Task<User> UpdateAsync(
        Guid id,
        string? firstName,
        string? lastName,
        string? countryCode,
        string? stateCode,
        string filingStatus,
        int taxPaymentFrequency,
        string language,
        string currency,
        CancellationToken ct);

    Task UpdatePasswordAsync(Guid id, string hashedPassword, CancellationToken ct);

    /// <summary>Leaves the account OAuth-only; used when an unverified password account is claimed by a verified OAuth identity.</summary>
    Task ClearPasswordAsync(Guid id, CancellationToken ct);

    /// <summary>A sign-in or sign-up: sets both last_logged_in_at and last_active_at.</summary>
    Task RecordLoginAsync(Guid id, DateTimeOffset at, CancellationToken ct);

    /// <summary>Sets last_active_at only if it is unset or older than <paramref name="throttle"/>; one statement, no read.</summary>
    /// <summary>Counts one login attempt in the current window (a new window starts once the old one is older than <paramref name="window"/>) and returns the count including this one.</summary>
    Task<int> TakeLoginAttemptAsync(Guid id, DateTime now, TimeSpan window, CancellationToken ct);

    Task ClearLoginAttemptsAsync(Guid id, CancellationToken ct);

    Task RecordActivityAsync(Guid id, DateTimeOffset at, TimeSpan throttle, CancellationToken ct);

    /// <summary>Also resets IsVerified to false, same as the underlying SQL.</summary>
    Task<User> UpdateEmailAsync(Guid id, string email, CancellationToken ct);

    Task SoftDeleteAsync(Guid id, CancellationToken ct);

    Task<User> SetEmailVerificationTokenAsync(Guid id, Guid token, DateTime expiresAt, DateTime lastSentAt, CancellationToken ct);
    Task<User> GetByVerificationTokenAsync(Guid token, CancellationToken ct);
    Task MarkVerifiedAsync(Guid id, CancellationToken ct);

    /// <summary>Stores a new password-reset code hash unless one was sent after <paramref name="resendAfter"/>; false means too soon. One atomic statement.</summary>
    Task<bool> SetPasswordResetCodeAsync(Guid id, string codeHash, DateTime expiresAt, DateTime sentAt, DateTime resendAfter, CancellationToken ct);

    /// <summary>Counts one guess and returns the stored hash, or null when there is no live code or the <paramref name="maxAttempts"/> are used up. Counted before the compare so concurrent guesses cannot exceed the limit.</summary>
    Task<string?> TakePasswordResetAttemptAsync(Guid id, DateTime now, int maxAttempts, CancellationToken ct);

    /// <summary>Sets the new password, clears the reset code and marks the account verified (the code proved the inbox).</summary>
    Task CompletePasswordResetAsync(Guid id, string hashedPassword, CancellationToken ct);

    Task<OAuthAccount> GetOAuthAccountAsync(string oauthName, string accountId, CancellationToken ct);
    Task<OAuthAccount> CreateOAuthAccountAsync(OAuthAccount account, CancellationToken ct);
    Task UpdateOAuthAccountRefreshTokenAsync(Guid oauthAccountId, string? refreshToken, CancellationToken ct);
    Task<List<OAuthAccount>> ListOAuthAccountsByUserAsync(Guid userId, CancellationToken ct);
}
