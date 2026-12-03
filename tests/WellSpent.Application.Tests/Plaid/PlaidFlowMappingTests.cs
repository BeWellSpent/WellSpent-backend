using WellSpent.Application.Plaid;
using WellSpent.Domain.Entities;
using Xunit;

namespace WellSpent.Application.Tests.Plaid;

public sealed class PlaidFlowMappingTests
{
    [Theory]
    [InlineData("MOBILE PAYMENT - THANK YOU", "LOAN_PAYMENTS", "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT", TransactionFlow.Payment)]
    [InlineData("ACME CORP DIRECT DEP", "INCOME", "INCOME_WAGES", TransactionFlow.Income)]
    [InlineData("IRS TREAS 310 TAX REF", "INCOME", "INCOME_TAX_REFUND", TransactionFlow.Income)]
    [InlineData("Zelle to Jordan", "TRANSFER_OUT", "TRANSFER_OUT_ACCOUNT_TRANSFER", TransactionFlow.Transfer)]
    [InlineData("Venmo from Alex", "TRANSFER_IN", "TRANSFER_IN_ACCOUNT_TRANSFER", TransactionFlow.Transfer)]
    [InlineData("ACME CORP PAYROLL", "TRANSFER_IN", "TRANSFER_IN_DEPOSIT", TransactionFlow.Income)] // payroll in the name wins
    [InlineData("payroll deposit", "", "", TransactionFlow.Income)]
    public void Resolve_FromPlaidClassification(string name, string primary, string detailed, string expected) =>
        Assert.Equal(expected, PlaidFlowMapping.Resolve(name, primary, detailed));

    [Theory]
    [InlineData("Car loan", "LOAN_PAYMENTS", "LOAN_PAYMENTS_CAR_PAYMENT")] // loan payments are spending
    [InlineData("To savings", "TRANSFER_OUT", "TRANSFER_OUT_SAVINGS")] // saving, filed under Savings
    [InlineData("WHOLE FOODS", "FOOD_AND_DRINK", "FOOD_AND_DRINK_GROCERIES")]
    public void Resolve_OrdinarySpendingIsLeftToTheSign(string name, string primary, string detailed) =>
        Assert.Null(PlaidFlowMapping.Resolve(name, primary, detailed));

    [Fact]
    public void NormalizeClassification_ReadsAnOlderCardSideLegAsTheCardPaymentItIs()
    {
        var (primary, detailed) = PlaidFlowMapping.NormalizeClassification("Payment Thank You-Mobile", -500m, "LOAN_DISBURSEMENTS", "LOAN_DISBURSEMENTS_OTHER_DISBURSEMENT");

        Assert.Equal(("LOAN_PAYMENTS", "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT"), (primary, detailed));
        Assert.Equal(TransactionFlow.Payment, PlaidFlowMapping.Resolve("Payment Thank You-Mobile", primary, detailed));
    }

    [Theory]
    [InlineData("Student loan disbursement", -500, "LOAN_DISBURSEMENTS_OTHER_DISBURSEMENT")] // a real disbursement keeps its classification
    [InlineData("Payment Thank You-Mobile", 500, "LOAN_DISBURSEMENTS_OTHER_DISBURSEMENT")] // money leaving is not a payment received
    [InlineData("Payment Thank You-Mobile", -500, "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT")] // already right
    public void NormalizeClassification_LeavesEverythingElseAlone(string name, int amount, string detailed)
    {
        var (_, result) = PlaidFlowMapping.NormalizeClassification(name, amount, "LOAN_DISBURSEMENTS", detailed);

        Assert.Equal(detailed, result);
    }
}
