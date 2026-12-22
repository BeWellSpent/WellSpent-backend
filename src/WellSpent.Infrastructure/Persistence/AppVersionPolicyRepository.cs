using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Infrastructure.Persistence;

public sealed class AppVersionPolicyRepository(NpgsqlDataSource dataSource) : IAppVersionPolicyRepository
{
    public async Task<AppVersionPolicy?> FindAsync(string platform, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<AppVersionPolicy>(
            "select platform as Platform, minimum_build as MinimumBuild, update_url as UpdateUrl, updated_at as UpdatedAt from app_version_policy where platform = @platform",
            new { platform });
    }
}
