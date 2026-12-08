using WellSpent.Application.Plaid;
using WellSpent.Domain.Abstractions;

namespace WellSpent.Application.Tests.Plaid;

public sealed class ReimportPoolTests
{
    private static readonly DateOnly Day = new(2026, 11, 20);

    private static PlaidRowKey Row(string id, string name = "Shop", decimal amount = 10m) => new(id, Day, amount, name);

    [Fact]
    public void ExistingRow_IsConsumedOnce()
    {
        var pool = ReimportPool.Build([Row("a")], new HashSet<string>());

        Assert.True(pool.TryConsume(Day, 10m, "Shop"));
        Assert.False(pool.TryConsume(Day, 10m, "Shop"));
    }

    [Fact]
    public void RealRepeatPurchase_OnlyOneIsSkipped()
    {
        var pool = ReimportPool.Build([Row("a")], new HashSet<string>());

        Assert.True(pool.TryConsume(Day, 10m, "Shop"));
        Assert.False(pool.TryConsume(Day, 10m, "Shop"));
    }

    [Fact]
    public void ExistingRowInIncomingBatch_IsLeftOutOfThePool()
    {
        var pool = ReimportPool.Build([Row("a")], new HashSet<string> { "a" });

        Assert.False(pool.TryConsume(Day, 10m, "Shop"));
    }

    [Theory]
    [InlineData(0, 11)]   // another amount
    [InlineData(4, 10)]   // same amount, too far apart
    [InlineData(-4, 10)]
    public void DifferentPurchase_IsNotMatched(int days, int amount)
    {
        var pool = ReimportPool.Build([Row("a")], new HashSet<string>());

        Assert.False(pool.TryConsume(Day.AddDays(days), amount, "Shop"));
    }

    [Fact]
    public void RenamedAndRedatedCopy_IsTheSameMovement()
    {
        // A bill matched to a fixed expense was renamed "Pse&g"; the new link sends it as the bank names it, two days later.
        var pool = ReimportPool.Build([Row("a", "Pse&g", 245.38m)], new HashSet<string>());

        Assert.True(pool.TryConsume(Day.AddDays(2), 245.38m, "PUBLIC SERVICE PSEG PPD ID: 4221212"));
        Assert.False(pool.TryConsume(Day.AddDays(2), 245.38m, "PUBLIC SERVICE PSEG PPD ID: 4221212"));
    }

    [Fact]
    public void ExactMatch_WinsOverANearerOne()
    {
        var pool = ReimportPool.Build([Row("a", "Zelle", 80m), new PlaidRowKey("b", Day.AddDays(1), 80m, "Zelle")], new HashSet<string>());

        Assert.True(pool.TryConsume(Day.AddDays(1), 80m, "Zelle"));   // takes b, its exact copy
        Assert.True(pool.TryConsume(Day, 80m, "Zelle"));              // a is still there for its own copy
        Assert.False(pool.TryConsume(Day, 80m, "Zelle"));             // a third would be a real new payment
    }
}
