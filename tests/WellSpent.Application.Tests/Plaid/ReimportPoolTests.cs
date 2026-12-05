using WellSpent.Application.Plaid;
using WellSpent.Domain.Abstractions;

namespace WellSpent.Application.Tests.Plaid;

public sealed class ReimportPoolTests
{
    private static readonly DateOnly Day = new(2026, 11, 20);

    private static PlaidRowKey Row(string id, string name = "Shop", decimal amount = 10m, string flow = "spend") => new(id, Day, amount, name, flow);

    [Fact]
    public void ExistingRow_IsConsumedOnce()
    {
        var pool = ReimportPool.Build([Row("a")], new HashSet<string>());

        Assert.True(pool.TryConsume(Day, 10m, "Shop", "spend"));
        Assert.False(pool.TryConsume(Day, 10m, "Shop", "spend"));
    }

    [Fact]
    public void RealRepeatPurchase_OnlyOneIsSkipped()
    {
        var pool = ReimportPool.Build([Row("a")], new HashSet<string>());

        Assert.True(pool.TryConsume(Day, 10m, "Shop", "spend"));
        Assert.False(pool.TryConsume(Day, 10m, "Shop", "spend"));
    }

    [Fact]
    public void ExistingRowInIncomingBatch_IsLeftOutOfThePool()
    {
        var pool = ReimportPool.Build([Row("a")], new HashSet<string> { "a" });

        Assert.False(pool.TryConsume(Day, 10m, "Shop", "spend"));
    }

    [Theory]
    [InlineData("Other", 10, "spend")]
    [InlineData("Shop", 11, "spend")]
    [InlineData("Shop", 10, "refund")]
    public void DifferentPurchase_IsNotMatched(string name, int amount, string flow)
    {
        var pool = ReimportPool.Build([Row("a")], new HashSet<string>());

        Assert.False(pool.TryConsume(Day, amount, name, flow));
    }
}
