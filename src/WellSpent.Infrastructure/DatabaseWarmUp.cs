using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace WellSpent.Infrastructure;

/// <summary>
/// Owns the one Npgsql data source and opens its first connection in the background, so a suspended Neon
/// compute wakes (and TLS/auth completes) while the host is still booting instead of on the first request.
/// </summary>
public static class DatabaseWarmUp
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>Pool shape mirrors the Go backend's conn.go: MinPoolSize=0 for scale-to-zero, MaxPoolSize=100.</summary>
    public static NpgsqlDataSource CreateDataSource(string databaseUrl, string applicationName)
    {
        var csBuilder = PostgresConnectionString.FromDatabaseUrl(databaseUrl);
        csBuilder.ApplicationName = applicationName;
        csBuilder.MinPoolSize = 0;
        csBuilder.MaxPoolSize = 100;
        return new NpgsqlDataSourceBuilder(csBuilder.ConnectionString).Build();
    }

    /// <summary>Fire-and-forget; never throws. The connection returns to the pool, ready for the first request.</summary>
    public static Task StartAsync(NpgsqlDataSource dataSource, ILogger logger) => Task.Run(async () =>
    {
        var started = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(Timeout);
        try
        {
            await using var command = dataSource.CreateCommand("select 1");
            await command.ExecuteScalarAsync(cts.Token);
            logger.LogInformation("db.warmup.ok elapsed_ms={ElapsedMs}", started.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("db.warmup.timeout after_ms={ElapsedMs} limit_ms={LimitMs}", started.ElapsedMilliseconds, (long)Timeout.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "db.warmup.failed elapsed_ms={ElapsedMs}", started.ElapsedMilliseconds);
        }
    });
}
