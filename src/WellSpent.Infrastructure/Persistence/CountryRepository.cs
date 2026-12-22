using Dapper;
using Npgsql;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Infrastructure.Persistence;

public sealed class CountryRepository(NpgsqlDataSource dataSource) : ICountryRepository
{
    public async Task<List<Country>> ListEnabledAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<Country>(
            "select code as Code, name as Name, is_enabled as IsEnabled, created_at as CreatedAt from countries where is_enabled order by name")).AsList();
    }

    public async Task<List<CountryFeature>> ListFeaturesAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<CountryFeature>(
            "select country_code as CountryCode, feature_name as FeatureName, is_enabled as IsEnabled from country_features order by country_code, feature_name")).AsList();
    }
}
