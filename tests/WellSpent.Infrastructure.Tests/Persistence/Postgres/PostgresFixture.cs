using Npgsql;
using Testcontainers.PostgreSql;
using WellSpent.Infrastructure.Persistence;
using Xunit;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

/// <summary>One throwaway Postgres 17 (same major as prod) with every migration applied, shared by the repository tests.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    /// <summary>A user row for tables whose created_by references users.</summary>
    public Guid UserId { get; private set; }

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        DataSource = NpgsqlDataSource.Create(_container.GetConnectionString());

        var migrations = Path.Combine(FindRepoRoot(), "db", "migrations");
        foreach (var file in Directory.GetFiles(migrations, "*.sql").OrderBy(f => f, StringComparer.Ordinal))
        {
            await using var cmd = DataSource.CreateCommand(GooseMigration.ExtractUpSection(await File.ReadAllTextAsync(file)));
            await cmd.ExecuteNonQueryAsync();
        }

        await using var user = DataSource.CreateCommand("insert into users (email) values ('repo-tests@example.com') returning id");
        UserId = (Guid)(await user.ExecuteScalarAsync())!;
    }

    public async Task DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await _container.DisposeAsync();
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var cmd = DataSource.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WellSpent.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("WellSpent.slnx not found above the test binaries");
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
