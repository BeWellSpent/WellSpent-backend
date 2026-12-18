using WellSpent.Application.Reports;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Tests.Reports;

public class AccountBalancesTests
{
    private static readonly DateOnly Today = new(2026, 12, 7);

    private static PaymentMethod Account(int type, decimal balance, string source = "plaid", DateOnly? asOf = null) => new()
    {
        Id = Guid.NewGuid(), Name = "A", PaymentTypeId = type, BalanceOwed = balance, BalanceSource = source,
        BalanceAsOf = new DateTimeOffset((asOf ?? Today).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
    };

    private static Transaction Row(PaymentMethod pm, decimal amount, DateOnly date, string flow = TransactionFlow.Spend, bool bank = true, bool excluded = false) => new()
    {
        Id = Guid.NewGuid(), PaymentMethodId = pm.Id, Amount = amount, Date = date, Flow = flow, IsExcluded = excluded,
        TransactionTypeId = 2, PlaidTransactionId = bank ? Guid.NewGuid().ToString() : null,
    };

    [Fact]
    public void Checking_WalksBackFromTheBank_ThroughBankRows_ExcludedIncluded()
    {
        var checking = Account(AccountBalances.CheckingTypeId, 2890.32m);
        var rows = new[]
        {
            Row(checking, 870.25m, Today.AddDays(-3), excluded: true),  // a matched bill: excluded from the budget, still left the account
            Row(checking, 999m, Today.AddDays(-2), bank: false),          // the app's own planned row never moves a balance
            Row(checking, -100m, Today.AddDays(-1), TransactionFlow.Income),
        };

        Assert.Equal(2890.32m + 870.25m - 100m, AccountBalances.At(checking, rows, Today.AddDays(-4)));
        Assert.Equal(2890.32m, AccountBalances.At(checking, rows, Today));
    }

    [Fact]
    public void Card_OwedRisesWithChargesAndFallsWithPayments()
    {
        var card = Account(AccountBalances.CreditTypeId, 500m);
        var rows = new[] { Row(card, 700m, Today.AddDays(-5)), Row(card, -1000m, Today.AddDays(-6), TransactionFlow.Payment) };

        Assert.Equal(800m, AccountBalances.At(card, rows, Today.AddDays(-7)));
        Assert.Equal(500m, AccountBalances.At(card, rows, Today));
    }

    [Fact]
    public void ManualAccount_WalksForwardFromTheEnteredBalance_SkippingExcludedRows()
    {
        var checking = Account(AccountBalances.CheckingTypeId, 1000m, "manual", Today.AddDays(-10));
        var rows = new[] { Row(checking, 200m, Today.AddDays(-5), bank: false), Row(checking, 50m, Today.AddDays(-4), bank: false, excluded: true) };

        Assert.Equal(800m, AccountBalances.At(checking, rows, Today));
    }

    [Theory]
    [InlineData("1280.81", "3000", "4280.81", "1280.81")]   // all paid: the old debt is cleared, the rest settled this period's charges
    [InlineData("2000", "3000", "800", "800")]       // a small payment all goes to the oldest debt
    [InlineData("0", "500", "500", "0")]         // nothing owed at the start: nothing paid toward earlier months
    public void PaidOff_OldestDebtFirst(string owedText, string chargedText, string paidText, string expectedText)
    {
        decimal owedAtStart = decimal.Parse(owedText), charged = decimal.Parse(chargedText), paid = decimal.Parse(paidText), expected = decimal.Parse(expectedText);
        var card = Account(AccountBalances.CreditTypeId, owedAtStart + charged - paid);
        var periods = new List<(DateOnly, DateOnly)> { (Today.AddDays(-60), Today.AddDays(-31)), (Today.AddDays(-30), Today) };
        var rows = new List<Transaction>
        {
            Row(card, owedAtStart, Today.AddDays(-50)),                       // tracked debt from the first period
            Row(card, charged, Today.AddDays(-20)),
            Row(card, -paid, Today.AddDays(-10), TransactionFlow.Payment),
        };

        var (earlier, before) = AccountBalances.PaidOff(card, rows, periods, 1);

        Assert.Equal(expected, earlier);
        Assert.Equal(0m, before);
    }

    [Fact]
    public void PaidOff_DebtFromBeforeTheBudget_IsClearedFirstAndOnce()
    {
        var card = Account(AccountBalances.CreditTypeId, 0m);
        var periods = new List<(DateOnly, DateOnly)> { (Today.AddDays(-60), Today.AddDays(-31)), (Today.AddDays(-30), Today) };
        var rows = new[]
        {
            Row(card, -250m, Today.AddDays(-40), TransactionFlow.Payment),   // first period pays 250 of the 400 from before the budget
            Row(card, -150m, Today.AddDays(-20), TransactionFlow.Payment),   // second pays the remaining 150
        };

        Assert.Equal((0m, 250m), AccountBalances.PaidOff(card, rows, periods, 0));
        Assert.Equal((0m, 150m), AccountBalances.PaidOff(card, rows, periods, 1));
    }

    [Fact]
    public void LeftAfterBills_InProgress_AddsIncomeStillDue_AndTakesBillsAndCards()
    {
        var cash = new CashFigures(2890.32m, null, null, 1155.77m, null, null);

        Assert.Equal(2890.32m + 1000m - 300m - 1155.77m, AccountBalances.LeftAfterBills(cash, ended: false, incomeStillExpected: 1000m, fixedToPay: 300m));
        Assert.Equal(2890.32m - 1155.77m, AccountBalances.LeftAfterBills(cash, ended: true, incomeStillExpected: 1000m, fixedToPay: 300m));
        Assert.Equal(2890.32m - 300m - 1155.77m, AccountBalances.LeftAfterBills(cash, ended: false, incomeStillExpected: -50m, fixedToPay: 300m)); // extra income never adds
    }

    [Fact]
    public void LeftAfterBills_WithoutChecking_IsNull() =>
        Assert.Null(AccountBalances.LeftAfterBills(new CashFigures(null, null, null, 500m, null, null), false, 0m, 0m));

    [Theory]
    [InlineData("900", "1400", "700", "1400")]   // the payment only cleared old debt, so every charge of this period is still owed
    [InlineData("500", "300", "600", "200")]     // 500 cleared the old debt, the last 100 went onto this period's 300
    [InlineData("0", "400", "0", "400")]         // no old debt: the whole balance is this period's
    public void For_CardsOwedThisPeriod_LeavesOutDebtFromEarlierPeriods(string oldText, string chargedText, string paidText, string expectedText)
    {
        decimal old = decimal.Parse(oldText), charged = decimal.Parse(chargedText), paid = decimal.Parse(paidText), expected = decimal.Parse(expectedText);
        var card = Account(AccountBalances.CreditTypeId, old + charged - paid);
        var periods = new List<(DateOnly, DateOnly)> { (Today.AddDays(-60), Today.AddDays(-31)), (Today.AddDays(-30), Today.AddDays(5)) };
        var rows = new Dictionary<Guid, List<Transaction>>
        {
            [card.Id] = [Row(card, old, Today.AddDays(-50)), Row(card, charged, Today.AddDays(-20)), Row(card, -paid, Today.AddDays(-10), TransactionFlow.Payment)],
        };

        var cash = AccountBalances.For([card], rows, periods, 1, Today);

        Assert.Equal(old + charged - paid, cash.CardsOwed);
        Assert.Equal(expected, cash.CardsOwedThisPeriod);
    }

    [Fact]
    public void LeftAfterBills_TakesOnlyThisPeriodsCardDebt_WhenKnown()
    {
        var cash = new CashFigures(1277.20m, null, null, 2280.39m, null, null, CardsOwedThisPeriod: 1382.27m);

        Assert.Equal(1277.20m - 500m - 1382.27m, AccountBalances.LeftAfterBills(cash, ended: false, incomeStillExpected: 0m, fixedToPay: 500m));
    }
}
