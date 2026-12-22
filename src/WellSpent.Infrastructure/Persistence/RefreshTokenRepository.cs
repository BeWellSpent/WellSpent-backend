using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Infrastructure.Persistence;

public sealed class RefreshTokenRepository(NpgsqlDataSource dataSource) : IRefreshTokenRepository
{
    // A new token for a (user, device) pair replaces the active one, atomically with the insert.
    private const string IssueSql =
        "with revoke as (update refresh_token set revoked_at = @now where user_id = @userId and device_id = @deviceId and revoked_at is null) " +
        "insert into refresh_token (user_id, device_id, token_hash, lifetime_seconds, created_at, session_started_at, expires_at) " +
        "values (@userId, @deviceId, @tokenHash, @lifetimeSeconds, @now, coalesce(@sessionStartedAt, @now), @expiresAt) returning " + SqlColumns.RefreshToken;
    private const string ByHashSql = "select " + SqlColumns.RefreshToken + " from refresh_token where token_hash = @tokenHash";
    private const string RevokeSql = "update refresh_token set revoked_at = @now where id = @id and revoked_at is null";
    private const string RevokeDeviceSql = "update refresh_token set revoked_at = @now where user_id = @userId and device_id = @deviceId and revoked_at is null";
    private const string RevokeUserSql = "update refresh_token set revoked_at = @now where user_id = @userId and revoked_at is null";

    public async Task<RefreshToken> IssueAsync(Guid userId, string deviceId, string tokenHash, int lifetimeSeconds, DateTime expiresAt, CancellationToken ct, DateTime? sessionStartedAt = null)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<RefreshToken>(IssueSql, new
        {
            now = DateTime.UtcNow, userId, deviceId, tokenHash, lifetimeSeconds, expiresAt, sessionStartedAt,
        });
    }

    public async Task<RefreshToken?> GetByHashAsync(string tokenHash, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<RefreshToken>(ByHashSql, new { tokenHash });
    }

    public async Task RevokeAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(RevokeSql, new { id, now = DateTime.UtcNow });
    }

    public async Task RevokeAllForDeviceAsync(Guid userId, string deviceId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(RevokeDeviceSql, new { userId, deviceId, now = DateTime.UtcNow });
    }

    public async Task RevokeAllForUserAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(RevokeUserSql, new { userId, now = DateTime.UtcNow });
    }
}
