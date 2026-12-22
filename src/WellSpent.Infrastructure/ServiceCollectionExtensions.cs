using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace WellSpent.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Wires <see cref="WellSpentDbContext"/> against the existing Postgres schema on a shared
    /// <see cref="NpgsqlDataSource"/> (see <see cref="DatabaseWarmUp.CreateDataSource"/>), so connections stay
    /// identifiable in pg_stat_activity and a warm-up connection is reused by EF. Pass one in to share it.
    /// </summary>
    public static IServiceCollection AddWellSpentDbContext(
        this IServiceCollection services, string databaseUrl, string applicationName, NpgsqlDataSource? dataSource = null)
    {
        dataSource ??= DatabaseWarmUp.CreateDataSource(databaseUrl, applicationName);
        services.AddSingleton(dataSource);
        services.AddDbContext<WellSpentDbContext>(options => options.UseNpgsql(dataSource));

        return services;
    }
}
