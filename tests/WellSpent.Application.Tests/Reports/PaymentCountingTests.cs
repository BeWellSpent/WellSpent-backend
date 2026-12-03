using WellSpent.Application.Reports;
using WellSpent.Domain.Entities;
using Xunit;

namespace WellSpent.Application.Tests.Reports;

public sealed class PaymentCountingTests
{
    private static readonly Guid Checking = Guid.NewGuid();
    private static readonly Guid Card = Guid.NewGuid();
    private static readonly Guid OtherCard = Guid.NewGuid();
    private static readonly IReadOnlySet<Guid> Cards = new HashSet<Guid> { Card, OtherCard };

    private static Transaction Leg(decimal amount, Guid method, int day = 1, bool excluded = false) =>
        new() { Id = Guid.NewGuid(), Amount = amount, Flow = TransactionFlow.Payment, PaymentMethodId = method, Date = new DateOnly(2026, 12, day), IsExcluded = excluded };

    [Fact]
    public void AMatchedPair_IsOnePayment_AtTheAmountThatLeft() =>
        Assert.Equal(300m, PaymentCounting.Total([Leg(300m, Checking), Leg(-300m, Card, day: 3)], Cards));

    [Fact]
    public void AnUnpairedRow_IsAPaymentOfItsOwn_OnEitherSide() =>
        Assert.Equal(200m + 290m, PaymentCounting.Total([Leg(200m, Checking), Leg(-290m, Card)], Cards));

    [Fact]
    public void AMonthWithPairsAndLoneRows_SumsEveryDistinctPaymentOnce()
    {
        // Two matched pairs, two lone outgoing rows and one lone card-side row: seven rows, five payments.
        var total = PaymentCounting.Total([
            Leg(300m, Checking), Leg(-300m, Card),
            Leg(20m, Checking), Leg(-20m, OtherCard),
            Leg(200m, Checking), Leg(1900m, Checking),
            Leg(-290m, Card, day: 2),
        ], Cards);

        Assert.Equal(300m + 20m + 200m + 1900m + 290m, total);
    }

    [Fact]
    public void RowsMoreThanFiveDaysApart_AreTwoPayments() =>
        Assert.Equal(1000m, PaymentCounting.Total([Leg(500m, Checking, day: 1), Leg(-500m, Card, day: 8)], Cards));

    [Fact]
    public void TheSameAccountOnBothSides_DoesNotPair() =>
        Assert.Equal(1000m, PaymentCounting.Total([Leg(500m, Checking), Leg(-500m, Checking)]));

    [Fact]
    public void EachRowJoinsAtMostOnePair()
    {
        // Two equal payments and one matching arrival: one pair, and the second outgoing row is still a payment.
        Assert.Equal(1000m, PaymentCounting.Total([Leg(500m, Checking), Leg(500m, Checking), Leg(-500m, Card)], Cards));
    }

    [Fact]
    public void ExcludedRowsAreIgnored() =>
        Assert.Equal(40m, PaymentCounting.Total([Leg(40m, Checking), Leg(900m, Checking, excluded: true)], Cards));

    [Fact]
    public void MoneyComingBackOnAnAccount_LowersTheTotal_ButNeverBelowZero()
    {
        Assert.Equal(60m, PaymentCounting.Total([Leg(100m, Checking), Leg(-40m, Guid.NewGuid())], Cards));
        Assert.Equal(0m, PaymentCounting.Total([Leg(-40m, Guid.NewGuid())], Cards));
    }
}
