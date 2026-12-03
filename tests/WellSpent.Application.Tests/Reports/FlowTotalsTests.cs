using WellSpent.Application.Reports;
using WellSpent.Domain.Entities;
using Xunit;

namespace WellSpent.Application.Tests.Reports;

public sealed class FlowTotalsTests
{
    private static Transaction OnMethod(decimal amount, Guid method)
    {
        var tx = Tx(amount, TransactionFlow.Payment);
        tx.PaymentMethodId = method;
        tx.Date = new DateOnly(2026, 12, 1);
        return tx;
    }

    private static Transaction Tx(decimal amount, string flow, bool excluded = false, int type = 2, bool paid = true) =>
        new() { Id = Guid.NewGuid(), Amount = amount, Flow = flow, IsExcluded = excluded, TransactionTypeId = type, IsPaid = paid };

    [Fact]
    public void Compute_SplitsMoneyByFlow_AsPositiveMagnitudes()
    {
        var totals = FlowTotals.Compute([
            Tx(84.20m, TransactionFlow.Spend),
            Tx(-31.99m, TransactionFlow.Refund),
            Tx(-3200m, TransactionFlow.Income),
            Tx(-40m, TransactionFlow.Transfer),
            Tx(1850m, TransactionFlow.Transfer),
        ]);

        Assert.Equal(84.20m, totals.Spent.ToDecimal());
        Assert.Equal(31.99m, totals.Refunds.ToDecimal());
        Assert.Equal(3200m, totals.Income.ToDecimal());
        Assert.Equal(40m, totals.TransfersIn.ToDecimal());
        Assert.Equal(1850m, totals.TransfersOut.ToDecimal());
        Assert.Equal(3200m + 31.99m + 40m, totals.MoneyIn.ToDecimal());
        Assert.Equal(84.20m + 1850m, totals.MoneyOut.ToDecimal());
    }

    [Fact]
    public void Compute_CardPaymentsStayOutOfMoneyOut() =>
        Assert.Equal(0m, FlowTotals.Compute([Tx(500m, TransactionFlow.Payment)]).MoneyOut.ToDecimal());

    [Fact]
    public void Compute_CountsACardPaymentOnce_WhenBothLegsAreLinked() =>
        Assert.Equal(500m, FlowTotals.Compute([OnMethod(500m, Guid.NewGuid()), OnMethod(-500m, Guid.NewGuid())]).PaidToCards.ToDecimal());

    [Fact]
    public void Compute_CountsACardPayment_WhenOnlyTheCardSideIsLinked() =>
        Assert.Equal(500m, FlowTotals.Compute([Tx(-500m, TransactionFlow.Payment)]).PaidToCards.ToDecimal());

    [Fact]
    public void Compute_SkipsExcludedRowsAndUnpaidFixedBills()
    {
        var totals = FlowTotals.Compute([
            Tx(100m, TransactionFlow.Spend, excluded: true),
            Tx(1850m, TransactionFlow.Spend, type: 1, paid: false),
            Tx(10m, TransactionFlow.Spend),
        ]);
        Assert.Equal(10m, totals.Spent.ToDecimal());
    }

    [Fact]
    public void Compute_OwnTransfers_AreCountedOnce_AndNeverInMoneyInOrOut()
    {
        var totals = FlowTotals.Compute([
            Tx(84.20m, TransactionFlow.Spend),
            Tx(500m, TransactionFlow.OwnTransfer),   // out of checking
            Tx(-500m, TransactionFlow.OwnTransfer),  // into savings
            Tx(-250m, TransactionFlow.OwnTransfer),  // a half-seen move
        ]);

        Assert.Equal(750m, totals.OwnTransfers!.Value.ToDecimal()); // the larger side: 500 + 250 in, 500 out
        Assert.Equal(84.20m, totals.MoneyOut.ToDecimal());
        Assert.Equal(0m, totals.MoneyIn.ToDecimal());
    }
    // ── Cards charged vs paid ────────────────────────────────────────────────

    private static readonly Guid Card = Guid.NewGuid();
    private static readonly IReadOnlySet<Guid> Cards = new HashSet<Guid> { Card };

    private static Transaction OnCard(decimal amount, string flow, bool excluded = false, int type = 2, bool paid = true)
    {
        var tx = Tx(amount, flow, excluded, type, paid);
        tx.PaymentMethodId = Card;
        return tx;
    }

    [Fact]
    public void Compute_CardsOwedChange_IsChargedMinusPaid_AndSignedBothWays()
    {
        var grew = FlowTotals.Compute([OnCard(500m, TransactionFlow.Spend), OnCard(-100m, TransactionFlow.Refund), OnCard(-150m, TransactionFlow.Payment)], Cards);
        Assert.Equal(400m, grew.CardsCharged!.Value.ToDecimal());
        Assert.Equal(250m, grew.CardsOwedChange!.Value.ToDecimal());

        var paidDown = FlowTotals.Compute([OnCard(100m, TransactionFlow.Spend), OnCard(-700m, TransactionFlow.Payment)], Cards);
        Assert.Equal(-600m, paidDown.CardsOwedChange!.Value.ToDecimal());
    }

    [Fact]
    public void Compute_CardsFigures_AreAbsentWithoutACreditCardInScope()
    {
        Assert.Null(FlowTotals.Compute([Tx(10m, TransactionFlow.Spend)]).CardsCharged);
        Assert.Null(FlowTotals.Compute([Tx(10m, TransactionFlow.Spend)], new HashSet<Guid>()).CardsOwedChange);
    }

    [Fact]
    public void Compute_CardsCharged_SkipsExcludedUnpaidFixedAndNonSpendingFlows()
    {
        var totals = FlowTotals.Compute([
            OnCard(100m, TransactionFlow.Spend, excluded: true),
            OnCard(60m, TransactionFlow.Spend, type: 1, paid: false),
            OnCard(-900m, TransactionFlow.Income),
            OnCard(25m, TransactionFlow.Spend),
        ], Cards);

        Assert.Equal(25m, totals.CardsCharged!.Value.ToDecimal());
    }

    [Fact]
    public void Compute_CardsCharged_IgnoresSpendingOnOtherMethods() =>
        Assert.Equal(0m, FlowTotals.Compute([Tx(75m, TransactionFlow.Spend)], Cards).CardsCharged!.Value.ToDecimal());
}
