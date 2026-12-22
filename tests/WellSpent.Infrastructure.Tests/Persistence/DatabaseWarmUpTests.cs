using Microsoft.Extensions.Logging;
using WellSpent.Infrastructure;
using Xunit;

namespace WellSpent.Infrastructure.Tests.Persistence;

public sealed class DatabaseWarmUpTests
{
    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Error)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    [Fact]
    public void CreateDataSource_UsesApplicationNameAndPoolShape()
    {
        using var ds = DatabaseWarmUp.CreateDataSource("postgresql://u:p@db.example.com:5432/app?sslmode=require", "wellspent-api-test");

        var cs = new Npgsql.NpgsqlConnectionStringBuilder(ds.ConnectionString);
        Assert.Equal("wellspent-api-test", cs.ApplicationName);
        Assert.Equal(0, cs.MinPoolSize);
        Assert.Equal(100, cs.MaxPoolSize);
        Assert.Equal("db.example.com", cs.Host);
    }

    [Fact]
    public async Task StartAsync_UnreachableDatabase_LogsWarningAndNeverThrows()
    {
        using var ds = DatabaseWarmUp.CreateDataSource("postgresql://u:p@127.0.0.1:1/app", "wellspent-api-test");
        var logger = new ListLogger();

        await DatabaseWarmUp.StartAsync(ds, logger);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("db.warmup.failed", entry.Message);
        Assert.NotNull(entry.Error);
    }
}
