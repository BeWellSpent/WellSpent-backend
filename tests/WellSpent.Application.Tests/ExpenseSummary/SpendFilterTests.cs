using WellSpent.Application.ExpenseSummary;
using WellSpent.Domain.Entities;
using Xunit;

namespace WellSpent.Application.Tests.ExpenseSummary;

public sealed class SpendFilterTests
{
    [Theory]
    [InlineData(TransactionFlow.Spend, false)]
    [InlineData(TransactionFlow.Refund, false)]
    [InlineData(TransactionFlow.Transfer, false)] // transfers count, signed: a Zelle to the landlord is rent
    [InlineData(TransactionFlow.Income, true)]
    [InlineData(TransactionFlow.Payment, true)]
    public void IsNonSpendTransaction_ByFlow(string flow, bool nonSpend) =>
        Assert.Equal(nonSpend, SpendFilter.IsNonSpendTransaction(new Transaction { Amount = 10m, Flow = flow }));

    [Fact]
    public void IsNonSpendTransaction_ExcludedFlag_WinsOverFlow() =>
        Assert.True(SpendFilter.IsNonSpendTransaction(new Transaction { Amount = 10m, Flow = TransactionFlow.Spend, IsExcluded = true }));

    [Fact]
    public void IsNonSpendTransaction_UnsavedRowWithNoFlow_IsSpend() =>
        Assert.False(SpendFilter.IsNonSpendTransaction(new Transaction { Amount = 10m }));

    [Theory]
    [InlineData(-250, "TRANSFER_IN_ACCOUNT_TRANSFER", true)]   // savings into checking funds spending, it doesn't refund any
    [InlineData(-50, "TRANSFER_IN_TRANSFER_IN_FROM_APPS", false)] // a friend's Zelle repays a cost
    [InlineData(78.34, "TRANSFER_OUT_ACCOUNT_TRANSFER", false)]   // a Wise payment abroad is real spending
    [InlineData(250, "TRANSFER_IN_ACCOUNT_TRANSFER", false)]      // only money coming in is neutral
    [InlineData(-250, null, false)]                               // a hand-entered transfer has no Plaid class
    public void IsNonSpendTransaction_OnlyMoneyMovedInFromOwnAccountsIsNeutral(double amount, string? pfc, bool nonSpend) =>
        Assert.Equal(nonSpend, SpendFilter.IsNonSpendTransaction(new Transaction { Amount = (decimal)amount, Flow = TransactionFlow.Transfer, PlaidPfcDetailed = pfc }));
}
