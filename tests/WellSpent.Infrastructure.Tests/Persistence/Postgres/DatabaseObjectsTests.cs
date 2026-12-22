using WellSpent.Domain.Entities;
using WellSpent.Infrastructure.Persistence;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

/// <summary>The functions, views and procedures from migration 000079, exercised directly.</summary>
[Collection(PostgresCollection.Name)]
public sealed class DatabaseObjectsTests(PostgresFixture db)
{
    [Theory]
    [InlineData("-5", "refund")]
    [InlineData("0", "spend")]
    [InlineData("12.5", "spend")]
    public async Task FlowBySign_ReSignsOnTheAmount(string amount, string expected) =>
        Assert.Equal(expected, await db.ScalarAsync<string>($"select transaction_flow_by_sign({amount}::numeric)"));

    [Theory]
    [InlineData("spend", "10", "-10", "refund")]
    [InlineData("refund", "-10", "10", "spend")]
    [InlineData("spend", "10", "10", "spend")]
    [InlineData("transfer", "10", "-10", "transfer")]
    [InlineData("income", "-10", "10", "income")]
    public async Task FlowOnAmount_ChangesOnlySpendAndRefundWhenTheAmountMoves(string flow, string oldAmount, string newAmount, string expected) =>
        Assert.Equal(expected, await db.ScalarAsync<string>($"select transaction_flow_on_amount('{flow}', {oldAmount}::numeric, {newAmount}::numeric)"));

    [Fact]
    public async Task CurrentBudgetPeriod_IsTheLatestStartDatePerProfile()
    {
        var profile = await db.SeedProfileAsync();
        var older = await db.SeedPeriodAsync(profile);
        var newer = await db.SeedPeriodAsync(profile);
        await db.ExecuteAsync($"update budget_period set start_date = '2020-01-01' where id = '{older}'");
        await db.ExecuteAsync($"update budget_period set start_date = '2020-02-01' where id = '{newer}'");

        var current = await db.ScalarAsync<Guid>($"select budget_period_id from current_budget_period where budget_profile_id = '{profile}'");
        Assert.Equal(newer, current);
    }

    [Fact]
    public async Task CreateTransferSuggestions_BatchesSuggestionsAndTheirItems_InInputOrder()
    {
        var repo = new TransferSuggestionRepository(db.DataSource);
        var profile = await db.SeedProfileAsync();
        var period = await db.SeedPeriodAsync(profile);
        var a = await db.SeedTransactionAsync(period, "A out", -10m, "transfer");
        var b = await db.SeedTransactionAsync(period, "A in", 10m, "transfer");
        var c = await db.SeedTransactionAsync(period, "Loose", -7m, "transfer");

        var pair = new TransferSuggestion
        {
            BudgetProfileId = profile, Kind = TransferSuggestion.Pair, Description = "pair",
            Items = [new TransferSuggestionTransaction { TransactionId = a }, new TransferSuggestionTransaction { TransactionId = b }],
        };
        var group = new TransferSuggestion
        {
            BudgetProfileId = profile, Kind = TransferSuggestion.Group, Direction = "out", Description = "group",
            Items = [new TransferSuggestionTransaction { TransactionId = c }],
        };
        await repo.CreateAsync([pair, group], CancellationToken.None);

        Assert.NotEqual(Guid.Empty, pair.Id);
        Assert.NotEqual(pair.Id, group.Id);
        Assert.Equal(2, (await repo.GetAsync(pair.Id, CancellationToken.None)).Items.Count);
        var loaded = await repo.GetAsync(group.Id, CancellationToken.None);
        Assert.Equal("out", loaded.Direction);
        Assert.Equal([c], loaded.Items.Select(i => i.TransactionId));
    }

    [Fact]
    public async Task CreateTransferSuggestions_IsAllOrNothing_WhenATransactionIsAlreadySuggested()
    {
        var repo = new TransferSuggestionRepository(db.DataSource);
        var profile = await db.SeedProfileAsync();
        var period = await db.SeedPeriodAsync(profile);
        var taken = await db.SeedTransactionAsync(period, "Taken", -1m, "transfer");
        var fresh = await db.SeedTransactionAsync(period, "Fresh", -2m, "transfer");
        await repo.CreateAsync([new TransferSuggestion
        {
            BudgetProfileId = profile, Kind = TransferSuggestion.Group, Direction = "out", Description = "first",
            Items = [new TransferSuggestionTransaction { TransactionId = taken }],
        }], CancellationToken.None);

        await Assert.ThrowsAnyAsync<Exception>(() => repo.CreateAsync([
            new TransferSuggestion
            {
                BudgetProfileId = profile, Kind = TransferSuggestion.Group, Direction = "out", Description = "ok",
                Items = [new TransferSuggestionTransaction { TransactionId = fresh }],
            },
            new TransferSuggestion
            {
                BudgetProfileId = profile, Kind = TransferSuggestion.Group, Direction = "out", Description = "clash",
                Items = [new TransferSuggestionTransaction { TransactionId = taken }],
            },
        ], CancellationToken.None));

        Assert.Single(await repo.ListPendingAsync(profile, CancellationToken.None));
    }
}
