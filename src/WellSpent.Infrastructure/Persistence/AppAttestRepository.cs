using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Infrastructure.Persistence;

public sealed class AppAttestRepository(NpgsqlDataSource dataSource) : IAppAttestRepository
{
    // Housekeeping rides the write path: nothing reads a challenge an hour after it expired.
    private const string CreateChallengeSql =
        "with purge as (delete from app_attest_challenge where expires_at < @stale) " +
        "insert into app_attest_challenge (challenge, expires_at) values (@challenge, @expiresAt)";
    private const string ConsumeChallengeSql =
        "update app_attest_challenge set used_at = @now where challenge = @challenge and used_at is null and expires_at > @now";
    private const string GetKeySql = "select " + SqlColumns.AppAttestKey + " from app_attest_key where key_id = @keyId";
    private const string SaveKeySql =
        "insert into app_attest_key (key_id, public_key, sign_count, environment) values (@keyId, @publicKey, @signCount, @environment) " +
        "on conflict (key_id) do update set public_key = excluded.public_key, sign_count = excluded.sign_count, environment = excluded.environment";
    private const string AdvanceCounterSql =
        "update app_attest_key set sign_count = @signCount, last_used_at = @now where key_id = @keyId and sign_count < @signCount";

    public async Task CreateChallengeAsync(string challenge, DateTime expiresAt, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(CreateChallengeSql, new { stale = DateTime.UtcNow.AddHours(-1), challenge, expiresAt });
    }

    public async Task<bool> ConsumeChallengeAsync(string challenge, DateTime now, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteAsync(ConsumeChallengeSql, new { challenge, now }) == 1;
    }

    public async Task<AppAttestKey?> GetKeyAsync(string keyId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<AppAttestKey>(GetKeySql, new { keyId });
    }

    public async Task SaveKeyAsync(AppAttestKey key, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(SaveKeySql, new { keyId = key.KeyId, publicKey = key.PublicKey, signCount = key.SignCount, environment = key.Environment });
    }

    public async Task<bool> AdvanceCounterAsync(string keyId, long signCount, DateTime now, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.ExecuteAsync(AdvanceCounterSql, new { keyId, signCount, now }) == 1;
    }
}
