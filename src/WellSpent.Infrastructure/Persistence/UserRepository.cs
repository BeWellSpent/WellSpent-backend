using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Infrastructure.Persistence;

public sealed class UserRepository(NpgsqlDataSource dataSource) : IUserRepository
{
    private const string ByIdSql = "select " + SqlColumns.User + " from users where id = @id";
    private const string ByEmailSql = "select " + SqlColumns.User + " from users where email = @email";
    private const string ByVerificationTokenSql = "select " + SqlColumns.User + " from users where email_verification_token = @token";
    private const string CreateSql =
        "insert into users (email, hashed_password, first_name, last_name, is_active, is_superuser, is_verified, country_code, state_code, " +
        "filing_status, tax_payment_frequency, language, currency, status, plan, account_type, attested) " +
        "values (@email, @hashedPassword, @firstName, @lastName, @isActive, @isSuperuser, @isVerified, @countryCode, @stateCode, " +
        "@filingStatus, @taxPaymentFrequency, @language, @currency, @status, @plan, @accountType, @attested) returning " + SqlColumns.User;
    private const string UpdateSql =
        "update users set first_name = @firstName, last_name = @lastName, country_code = @countryCode, state_code = @stateCode, " +
        "filing_status = @filingStatus, tax_payment_frequency = @taxPaymentFrequency, language = @language, currency = @currency " +
        "where id = @id returning " + SqlColumns.User;
    private const string UpdatePasswordSql = "update users set hashed_password = @hashedPassword where id = @id";
    private const string ClearPasswordSql = "update users set hashed_password = null where id = @id";
    private const string RecordLoginSql = "update users set last_logged_in_at = @at, last_active_at = @at where id = @id";
    private const string RecordActivitySql = "update users set last_active_at = @at where id = @id and (last_active_at is null or last_active_at < @staleBefore)";
    // Clearing is_verified is the point: the new address is unproven until its own link is redeemed.
    private const string UpdateEmailSql = "update users set email = @email, is_verified = false where id = @id returning " + SqlColumns.User;
    private const string SoftDeleteSql = "update users set status = 'disabled', is_active = false, active_until = @activeUntil where id = @id";
    private const string SetVerificationTokenSql =
        "update users set email_verification_token = @token, email_verification_expires_at = @expiresAt, email_verification_last_sent_at = @lastSentAt " +
        "where id = @id returning " + SqlColumns.User;
    private const string MarkVerifiedSql =
        "update users set is_verified = true, email_verification_token = null, email_verification_expires_at = null where id = @id";
    private const string SetResetCodeSql =
        "update users set password_reset_code_hash = @codeHash, password_reset_expires_at = @expiresAt, password_reset_attempts = 0, password_reset_last_sent_at = @sentAt " +
        "where id = @id and (password_reset_last_sent_at is null or password_reset_last_sent_at <= @resendAfter)";
    private const string TakeResetAttemptSql =
        "update users set password_reset_attempts = password_reset_attempts + 1 " +
        "where id = @id and password_reset_code_hash is not null and password_reset_expires_at > @now and password_reset_attempts < @maxAttempts " +
        "returning password_reset_code_hash";
    private const string CompleteResetSql =
        "update users set hashed_password = @hashedPassword, is_verified = true, email_verification_token = null, email_verification_expires_at = null, " +
        "password_reset_code_hash = null, password_reset_expires_at = null, password_reset_attempts = 0 where id = @id";
    private const string TakeLoginAttemptSql =
        "update users set " +
        "login_attempt_count = case when login_window_started_at is null or login_window_started_at <= @windowStart then 1 else login_attempt_count + 1 end, " +
        "login_window_started_at = case when login_window_started_at is null or login_window_started_at <= @windowStart then @now else login_window_started_at end " +
        "where id = @id returning login_attempt_count";
    private const string ClearLoginAttemptsSql = "update users set login_attempt_count = 0, login_window_started_at = null where id = @id";
    private const string OAuthByAccountSql = "select " + SqlColumns.OAuthAccount + " from oauth_account where oauth_name = @oauthName and account_id = @accountId";
    private const string CreateOAuthSql =
        "insert into oauth_account (user_id, oauth_name, account_id, account_email, refresh_token) " +
        "values (@userId, @oauthName, @accountId, @accountEmail, @refreshToken) returning " + SqlColumns.OAuthAccount;
    private const string UpdateOAuthRefreshSql = "update oauth_account set refresh_token = @refreshToken where id = @id";
    private const string OAuthByUserSql = "select " + SqlColumns.OAuthAccount + " from oauth_account where user_id = @userId order by oauth_name";

    public async Task<User> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<UserRow>(ByIdSql, new { id }))?.ToEntity() ?? throw new NotFoundException("user", id.ToString());
    }

    public async Task<User> GetByEmailAsync(string email, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<UserRow>(ByEmailSql, new { email }))?.ToEntity() ?? throw new NotFoundException("user", email);
    }

    public async Task<User> CreateAsync(User user, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleAsync<UserRow>(CreateSql, new
        {
            email = user.Email, hashedPassword = user.HashedPassword, firstName = user.FirstName, lastName = user.LastName,
            isActive = user.IsActive, isSuperuser = user.IsSuperuser, isVerified = user.IsVerified,
            countryCode = user.CountryCode, stateCode = user.StateCode, filingStatus = user.FilingStatus,
            taxPaymentFrequency = user.TaxPaymentFrequency, language = user.Language, currency = user.Currency,
            status = user.Status, plan = user.Plan, accountType = user.AccountType, attested = user.Attested,
        });
        return row.ToEntity();
    }

    public async Task<User> UpdateAsync(
        Guid id, string? firstName, string? lastName, string? countryCode, string? stateCode,
        string filingStatus, int taxPaymentFrequency, string language, string currency, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<UserRow>(UpdateSql, new
        {
            id, firstName, lastName, countryCode, stateCode, filingStatus, taxPaymentFrequency, language, currency,
        }))?.ToEntity() ?? throw new NotFoundException("user", id.ToString());
    }

    public async Task UpdatePasswordAsync(Guid id, string hashedPassword, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        if (await conn.ExecuteAsync(UpdatePasswordSql, new { id, hashedPassword }) == 0)
        {
            throw new NotFoundException("user", id.ToString());
        }
    }

    public async Task ClearPasswordAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(ClearPasswordSql, new { id });
    }

    public async Task RecordLoginAsync(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(RecordLoginSql, new { id, at });
    }

    public async Task RecordActivityAsync(Guid id, DateTimeOffset at, TimeSpan throttle, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(RecordActivitySql, new { id, at, staleBefore = at - throttle });
    }

    public async Task<User> UpdateEmailAsync(Guid id, string email, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<UserRow>(UpdateEmailSql, new { id, email }))?.ToEntity() ?? throw new NotFoundException("user", id.ToString());
    }

    public async Task SoftDeleteAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        if (await conn.ExecuteAsync(SoftDeleteSql, new { id, activeUntil = DateTime.UtcNow.AddDays(30) }) == 0)
        {
            throw new NotFoundException("user", id.ToString());
        }
    }

    public async Task<User> SetEmailVerificationTokenAsync(Guid id, Guid token, DateTime expiresAt, DateTime lastSentAt, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<UserRow>(SetVerificationTokenSql, new { id, token, expiresAt, lastSentAt }))?.ToEntity() ?? throw new NotFoundException("user", id.ToString());
    }

    public async Task<User> GetByVerificationTokenAsync(Guid token, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryFirstOrDefaultAsync<UserRow>(ByVerificationTokenSql, new { token }))?.ToEntity() ?? throw new NotFoundException("user", token.ToString());
    }

    public async Task MarkVerifiedAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        if (await conn.ExecuteAsync(MarkVerifiedSql, new { id }) == 0)
        {
            throw new NotFoundException("user", id.ToString());
        }
    }

    public async Task<bool> SetPasswordResetCodeAsync(Guid id, string codeHash, DateTime expiresAt, DateTime sentAt, DateTime resendAfter, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteAsync(SetResetCodeSql, new { id, codeHash, expiresAt, sentAt, resendAfter }) > 0;
    }

    public async Task<string?> TakePasswordResetAttemptAsync(Guid id, DateTime now, int maxAttempts, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<string>(TakeResetAttemptSql, new { id, now, maxAttempts });
    }

    public async Task<int> TakeLoginAttemptAsync(Guid id, DateTime now, TimeSpan window, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var windowStart = now - window;
        return await conn.QueryFirstOrDefaultAsync<int>(TakeLoginAttemptSql, new { id, now, windowStart });
    }

    public async Task ClearLoginAttemptsAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(ClearLoginAttemptsSql, new { id });
    }

    public async Task CompletePasswordResetAsync(Guid id, string hashedPassword, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        if (await conn.ExecuteAsync(CompleteResetSql, new { id, hashedPassword }) == 0)
        {
            throw new NotFoundException("user", id.ToString());
        }
    }

    public async Task<OAuthAccount> GetOAuthAccountAsync(string oauthName, string accountId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<OAuthAccount>(OAuthByAccountSql, new { oauthName, accountId })
            ?? throw new NotFoundException("oauth_account", $"{oauthName}:{accountId}");
    }

    public async Task<OAuthAccount> CreateOAuthAccountAsync(OAuthAccount account, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<OAuthAccount>(CreateOAuthSql, new
        {
            userId = account.UserId, oauthName = account.OauthName, accountId = account.AccountId,
            accountEmail = account.AccountEmail, refreshToken = account.RefreshToken,
        });
    }

    public async Task UpdateOAuthAccountRefreshTokenAsync(Guid oauthAccountId, string? refreshToken, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        if (await conn.ExecuteAsync(UpdateOAuthRefreshSql, new { id = oauthAccountId, refreshToken }) == 0)
        {
            throw new NotFoundException("oauth_account", oauthAccountId.ToString());
        }
    }

    public async Task<List<OAuthAccount>> ListOAuthAccountsByUserAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<OAuthAccount>(OAuthByUserSql, new { userId })).AsList();
    }
}
