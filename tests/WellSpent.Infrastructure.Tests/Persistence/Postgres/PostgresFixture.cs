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

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var cmd = DataSource.CreateCommand(sql);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>A second user, so ownership and sharing cases have someone to differ from.</summary>
    public Task<Guid> SeedUserAsync(string? email = null) =>
        ScalarAsync<Guid>($"insert into users (email) values ('{email ?? $"{Guid.NewGuid():N}@example.com"}') returning id");

    public Task<Guid> SeedProfileAsync(Guid? ownerId = null) =>
        ScalarAsync<Guid>($"insert into budget_profile (user_id, name) values ('{ownerId ?? UserId}', 'Test budget') returning id");

    public Task<Guid> SeedPeriodAsync(Guid profileId, bool archived = false) =>
        ScalarAsync<Guid>($"insert into budget_period (budget_profile_id, start_date, end_date, is_archived) values ('{profileId}', '2026-08-01', '2026-08-31', {archived}) returning id");

    public Task<Guid> SeedTransactionAsync(Guid periodId, string name, decimal amount, string flow = "spend", string date = "2026-08-10") =>
        ScalarAsync<Guid>($"insert into transaction (name, amount, budget_period_id, flow, date) values ('{name}', {amount}, '{periodId}', '{flow}', '{date}') returning id");

    public Task<int> SeedPersonAsync(Guid profileId) =>
        ScalarAsync<int>($"insert into budget_to_profile_mapping (budget_profile_id, user_name) values ('{profileId}', 'Person') returning id");

    public Task<int> AnyCategoryAsync() => ScalarAsync<int>("select id from category order by id limit 1");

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
