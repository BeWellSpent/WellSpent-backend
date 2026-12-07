using WellSpent.Application.Reports;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Tests.Reports;

public class CardBalancesTests
{
    private static readonly DateOnly[] Ends = [new(2026, 9, 30), new(2026, 10, 31), new(2026, 11, 30)];

    private static PaymentMethod Card(decimal owed, string source, DateOnly asOf) =>
        new() { Name = "Card", BalanceOwed = owed, BalanceSource = source, BalanceAsOf = new DateTimeOffset(asOf.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) };

    [Fact]
    public void Plaid_LatestPeriodIsTheBanksFigure_AndEarlierOnesUndoWhatMovedAfter()
    {
        var owed = CardBalances.OwedByPeriod(Card(1000m, "plaid", new DateOnly(2026, 12, 1)), Ends, [0m, -600m, 200m]);

        Assert.Equal(1000m, owed[2]);
        Assert.Equal(800m, owed[1]);   // 1000 less November's +200
        Assert.Equal(1400m, owed[0]);  // 800 less October's -600
    }

    [Fact]
    public void Manual_WalksForwardsFromTheOpeningBalance_AndSkipsPeriodsThatEndedBefore()
    {
        var owed = CardBalances.OwedByPeriod(Card(500m, "manual", new DateOnly(2026, 10, 1)), Ends, [999m, 300m, -800m]);

        Assert.Null(owed[0]);
        Assert.Equal(800m, owed[1]);   // 500 + 300
        Assert.Equal(0m, owed[2]);     // 800 - 800: paid off
    }

    [Fact]
    public void NoBalance_GivesNoFigures() =>
        Assert.All(CardBalances.OwedByPeriod(new PaymentMethod { Name = "Card" }, Ends, [1m, 2m, 3m]), o => Assert.Null(o));

    [Fact]
    public void Movement_CountsChargesRefundsAndPayments_NotExcludedRows()
    {
        var card = Guid.NewGuid();
        var other = Guid.NewGuid();
        Transaction Row(decimal amount, string flow, Guid method, bool excluded = false) =>
            new() { Id = Guid.NewGuid(), Amount = amount, Flow = flow, PaymentMethodId = method, IsExcluded = excluded, TransactionTypeId = 2, Date = new DateOnly(2026, 11, 5) };

        var net = CardBalances.Movement([
            Row(100m, TransactionFlow.Spend, card),
            Row(-20m, TransactionFlow.Refund, card),
            Row(-70m, TransactionFlow.Payment, card),
            Row(999m, TransactionFlow.Spend, card, excluded: true),
            Row(50m, TransactionFlow.Spend, other),
        ], card);

        Assert.Equal(10m, net);
    }

    private static Transaction CardRow(Guid card, decimal amount, string flow) =>
        new() { Id = Guid.NewGuid(), Amount = amount, Flow = flow, PaymentMethodId = card, TransactionTypeId = 2, Date = new DateOnly(2026, 11, 5) };

    [Theory]
    [InlineData(0, 4280.81, 1280.81)]   // owed 1280.81 at start, 3000 charged, all 4280.81 paid: 1280.81 was earlier debt
    [InlineData(4200, 800, 800)]        // 2000 owed at start: a smaller payment all goes to the oldest debt
    [InlineData(2500, 3000, 2500)]      // the part beyond the earlier debt settles this period's charges
    public void PaidToEarlierDebt_OldestDebtFirst_NeverMoreThanWhatWasOwedAtStart(double endOwed, double paid, double expected)
    {
        var card = Guid.NewGuid();
        var rows = new[] { CardRow(card, 3000m, TransactionFlow.Spend), CardRow(card, -(decimal)paid, TransactionFlow.Payment) };
        var movement = CardBalances.Movement(rows, card);

        Assert.Equal((decimal)expected, CardBalances.PaidToEarlierDebt(rows, card, (decimal)endOwed, movement));
    }

    [Fact]
    public void PaidToEarlierDebt_NothingOwedAtStart_IsZero()
    {
        var card = Guid.NewGuid();
        var rows = new[] { CardRow(card, 500m, TransactionFlow.Spend), CardRow(card, -500m, TransactionFlow.Payment) };

        Assert.Equal(0m, CardBalances.PaidToEarlierDebt(rows, card, 0m, CardBalances.Movement(rows, card)));
    }

    [Fact]
    public void Movement_FromADate_IgnoresEarlierRows()
    {
        var card = Guid.NewGuid();
        var rows = new[]
        {
            new Transaction { Id = Guid.NewGuid(), Amount = 40m, Flow = TransactionFlow.Spend, PaymentMethodId = card, TransactionTypeId = 2, Date = new DateOnly(2026, 10, 1) },
            new Transaction { Id = Guid.NewGuid(), Amount = 60m, Flow = TransactionFlow.Spend, PaymentMethodId = card, TransactionTypeId = 2, Date = new DateOnly(2026, 10, 10) },
        };

        Assert.Equal(60m, CardBalances.Movement(rows, card, new DateOnly(2026, 10, 5)));
    }
}
