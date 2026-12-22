using System.Transactions;
using Transaction = WellSpent.Domain.Entities.Transaction;
using WellSpent.Infrastructure.Persistence;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

/// <summary>The ops tool wraps several repository calls in one TransactionScope and relies on it to roll them all back.</summary>
[Collection(PostgresCollection.Name)]
public sealed class AmbientTransactionTests(PostgresFixture db)
{
    private static readonly TransactionOptions Options = new() { Timeout = TimeSpan.FromMinutes(1) };

    private async Task<(TransactionRepository Repo, Guid Period)> SeedAsync()
    {
        var profile = await db.SeedProfileAsync();
        return (new TransactionRepository(db.DataSource), await db.SeedPeriodAsync(profile));
    }

    private static Transaction NewTx(Guid period, string name) =>
        new() { Name = name, Amount = 5m, PlannedAmount = 5m, BudgetPeriodId = period, TransactionTypeId = 2, TransactionFrequencyId = 1 };

    [Fact]
    public async Task SeveralRepositoryCalls_AreUndoneTogether_WhenTheScopeIsNotCompleted()
    {
        var (repo, period) = await SeedAsync();
        using (new TransactionScope(TransactionScopeOption.Required, Options, TransactionScopeAsyncFlowOption.Enabled))
        {
            await repo.CreateTransactionAsync(NewTx(period, "one"), CancellationToken.None);
            await repo.CreateTransactionAsync(NewTx(period, "two"), CancellationToken.None);
            Assert.Equal(2, (await repo.ListTransactionsAsync(period, null, null, null, CancellationToken.None)).Count);
        }

        Assert.Empty(await repo.ListTransactionsAsync(period, null, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task SeveralRepositoryCalls_AreKeptTogether_WhenTheScopeCompletes()
    {
        var (repo, period) = await SeedAsync();
        using (var scope = new TransactionScope(TransactionScopeOption.Required, Options, TransactionScopeAsyncFlowOption.Enabled))
        {
            await repo.CreateTransactionAsync(NewTx(period, "one"), CancellationToken.None);
            await repo.CreateTransactionAsync(NewTx(period, "two"), CancellationToken.None);
            scope.Complete();
        }

        Assert.Equal(2, (await repo.ListTransactionsAsync(period, null, null, null, CancellationToken.None)).Count);
    }
}
