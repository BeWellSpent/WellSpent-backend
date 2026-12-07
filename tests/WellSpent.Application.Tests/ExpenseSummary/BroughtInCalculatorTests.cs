using WellSpent.Application.ExpenseSummary;
using WellSpent.Domain.Entities;
using Xunit;

namespace WellSpent.Application.Tests.ExpenseSummary;

public sealed class BroughtInCalculatorTests
{
    private static EarlierPersonPeriod P(decimal left, bool active = true) => new(left, active);

    [Fact]
    public void NoEarlierPeriods_IsNull() =>
        Assert.Null(BroughtInCalculator.Compute([]));

    [Fact]
    public void NeverTookPart_IsNull() =>
        Assert.Null(BroughtInCalculator.Compute([P(1500, false), P(1500, false)]));

    [Fact]
    public void SumsEveryEarlierPeriod_PositiveAndNegative() =>
        Assert.Equal(200m, BroughtInCalculator.Compute([P(700), P(-500)]));

    [Fact]
    public void ShortfallStaysUntilLaterMonthsPayItBack() =>
        Assert.Equal(-300m, BroughtInCalculator.Compute([P(-1000), P(400), P(300)]));

    [Fact]
    public void StartsAtTheFirstActivePeriod_NotBefore() =>
        // Joined in the third month: the two earlier months of planned income are not credited.
        Assert.Equal(600m, BroughtInCalculator.Compute([P(1500, false), P(1500, false), P(400), P(200)]));

    [Fact]
    public void AnInactivePeriodAfterTheFirstActiveOneStillCounts() =>
        Assert.Equal(1900m, BroughtInCalculator.Compute([P(400), P(1500, false)]));

    [Fact]
    public void TookPart_ByAnIncomeEntry()
    {
        var data = Data(incomeEntries: [new IncomeEntry { BudgetPersonId = 1 }]);
        Assert.True(BroughtInCalculator.TookPart(data, new BudgetPerson { Id = 1, Role = "admin" }));
    }

    [Fact]
    public void TookPart_ByAnExcludedTransactionOnTheirMethod()
    {
        var method = new PaymentMethod { Id = Guid.NewGuid(), Name = "Card", BudgetPersonId = 1 };
        var data = Data(methods: [method], transactions: [new Transaction { PaymentMethodId = method.Id, IsExcluded = true }]);
        Assert.True(BroughtInCalculator.TookPart(data, new BudgetPerson { Id = 1, Role = "admin" }));
    }

    [Fact]
    public void DidNotTakePart_WhenOnlyAnotherPersonHasActivity()
    {
        var theirs = new PaymentMethod { Id = Guid.NewGuid(), Name = "Card", BudgetPersonId = 2 };
        var data = Data(methods: [theirs], transactions: [new Transaction { PaymentMethodId = theirs.Id }],
            incomeEntries: [new IncomeEntry { BudgetPersonId = 2 }]);
        Assert.False(BroughtInCalculator.TookPart(data, new BudgetPerson { Id = 1, Role = "admin" }));
    }

    [Fact]
    public void DidNotTakePart_WithNoMethodsOrEntries() =>
        Assert.False(BroughtInCalculator.TookPart(Data(), new BudgetPerson { Id = 1, Role = "admin" }));

    private static ExpenseSummaryData Data(List<PaymentMethod>? methods = null, List<Transaction>? transactions = null, List<IncomeEntry>? incomeEntries = null) => new()
    {
        Period = new BudgetPeriod(), People = [], Allocations = [], SavingsSources = [], ActiveFixedExpenses = [], IncomeSources = [],
        IncomeEntries = incomeEntries ?? [], PaymentMethods = methods ?? [], AllTransactions = transactions ?? [],
        Transactions = [], IncomeTransactions = [], Now = DateOnly.FromDateTime(DateTime.UtcNow),
    };
}
