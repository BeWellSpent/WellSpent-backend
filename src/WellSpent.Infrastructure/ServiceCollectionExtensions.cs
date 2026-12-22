using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace WellSpent.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the one shared <see cref="NpgsqlDataSource"/> (see <see cref="DatabaseWarmUp.CreateDataSource"/>) every
    /// repository opens its connections from, so they stay identifiable in pg_stat_activity. Pass one in to share a warmed-up pool.
    /// </summary>
    public static IServiceCollection AddWellSpentDataSource(
        this IServiceCollection services, string databaseUrl, string applicationName, NpgsqlDataSource? dataSource = null)
    {
        dataSource ??= DatabaseWarmUp.CreateDataSource(databaseUrl, applicationName);
        services.AddSingleton(dataSource);

        return services;
    }
}
