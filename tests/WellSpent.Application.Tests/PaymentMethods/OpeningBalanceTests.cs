using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Common;
using WellSpent.Application.PaymentMethods;
using WellSpent.Application.PaymentMethods.CreatePaymentMethod;
using WellSpent.Application.PaymentMethods.SetPaymentMethodOpeningBalance;
using WellSpent.Application.Plaid;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.PaymentMethods;

public sealed class OpeningBalanceTests
{
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly Guid _userId = Guid.NewGuid();

    private SetPaymentMethodOpeningBalanceCommandHandler Handler() =>
        new(_transactions, _profiles, new BudgetAccessGuard(_profiles), NullLogger<SetPaymentMethodOpeningBalanceCommandHandler>.Instance);

    private PaymentMethod Card(int type = 2, string? plaidAccount = null)
    {
        var m = new PaymentMethod { Id = Guid.NewGuid(), Name = "Card", PaymentTypeId = type, UserId = _userId, PlaidAccountId = plaidAccount };
        _transactions.GetPaymentMethodAsync(m.Id, Arg.Any<CancellationToken>()).Returns(m);
        return m;
    }

    [Fact]
    public async Task SetsAManualCreditCardsBalanceAsManual()
    {
        var card = Card();

        await Handler().Handle(new SetPaymentMethodOpeningBalanceCommand(_userId, card.Id, 750m, new DateOnly(2026, 11, 1)), CancellationToken.None);

        await _transactions.Received(1).SetPaymentMethodBalanceAsync(card.Id, 750m, new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), "manual", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(1, null)]         // cash has no balance to track
    [InlineData(2, "plaid-acct")] // the bank supplies this one
    [InlineData(3, "plaid-acct")]
    public async Task RefusesACardThatIsNotAManualCreditCard(int type, string? plaidAccount)
    {
        var card = Card(type, plaidAccount);

        await Assert.ThrowsAsync<AppValidationException>(() => Handler().Handle(
            new SetPaymentMethodOpeningBalanceCommand(_userId, card.Id, 10m, new DateOnly(2026, 11, 1)), CancellationToken.None));
        await _transactions.DidNotReceive().SetPaymentMethodBalanceAsync(Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefusesANegativeBalance_AndSomeoneElsesCard()
    {
        var card = Card();
        await Assert.ThrowsAsync<AppValidationException>(() => Handler().Handle(
            new SetPaymentMethodOpeningBalanceCommand(_userId, card.Id, -1m, new DateOnly(2026, 11, 1)), CancellationToken.None));
        await Assert.ThrowsAsync<ForbiddenException>(() => Handler().Handle(
            new SetPaymentMethodOpeningBalanceCommand(Guid.NewGuid(), card.Id, 1m, new DateOnly(2026, 11, 1)), CancellationToken.None));
    }

    [Fact]
    public async Task CreatingACardOrCheckingWithAnOpeningBalance_StoresIt_ButCashIgnoresIt()
    {
        var created = new PaymentMethod { Id = Guid.NewGuid(), Name = "Card" };
        _transactions.CreatePaymentMethodAsync(Arg.Any<PaymentMethod>(), Arg.Any<CancellationToken>()).Returns(created);
        _transactions.GetPaymentMethodAsync(created.Id, Arg.Any<CancellationToken>()).Returns(created);
        var handler = new CreatePaymentMethodCommandHandler(_transactions);

        await handler.Handle(new CreatePaymentMethodCommand(_userId, "Card", "credit", 1, "#fff", 300m, new DateOnly(2026, 11, 1)), CancellationToken.None);
        await handler.Handle(new CreatePaymentMethodCommand(_userId, "Checking", "debit", 1, "#fff", 300m, null), CancellationToken.None);
        await handler.Handle(new CreatePaymentMethodCommand(_userId, "Wallet", "cash", 1, "#fff", 300m, null), CancellationToken.None);

        await _transactions.Received(2).SetPaymentMethodBalanceAsync(created.Id, 300m, Arg.Any<DateTimeOffset>(), "manual", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlaidBalances_AreStoredForCardsCheckingAndSavings_NotInvestments()
    {
        var credit = new PaymentMethod { Id = Guid.NewGuid(), Name = "Visa", PaymentTypeId = 2, PlaidAccountId = "a-credit" };
        var checking = new PaymentMethod { Id = Guid.NewGuid(), Name = "Checking", PaymentTypeId = 3, PlaidAccountId = "a-checking" };
        _transactions.GetPaymentMethodByPlaidAccountIdAsync("a-credit", Arg.Any<CancellationToken>()).Returns(credit);
        _transactions.GetPaymentMethodByPlaidAccountIdAsync("a-checking", Arg.Any<CancellationToken>()).Returns(checking);
        var sync = new PlaidPaymentMethodSync(_profiles, _transactions, NullLogger<PlaidPaymentMethodSync>.Instance);

        var updated = await sync.ApplyBalancesAsync(new PlaidItem { Id = Guid.NewGuid(), AccessToken = "t", ItemId = "i" }, [
            new PlaidLinkedAccount("a-credit", "Visa", "1234", "credit", "credit card", 421.5m),
            new PlaidLinkedAccount("a-checking", "Checking", "9", "depository", "checking", 9000m),
            new PlaidLinkedAccount("a-nobalance", "Other", "5", "credit", "credit card", null),
            new PlaidLinkedAccount("a-brokerage", "Brokerage", "7", "investment", "brokerage", 50000m),
        ], CancellationToken.None);

        Assert.Equal(2, updated);
        await _transactions.Received(1).SetPaymentMethodBalanceAsync(credit.Id, 421.5m, Arg.Any<DateTimeOffset>(), "plaid", Arg.Any<CancellationToken>());
        await _transactions.Received(1).SetPaymentMethodBalanceAsync(checking.Id, 9000m, Arg.Any<DateTimeOffset>(), "plaid", Arg.Any<CancellationToken>());
    }
}

public sealed class PaymentMethodBankLinkedTests
{
    [Theory]
    [InlineData("acct-1", true)]
    [InlineData(null, false)]
    public void ToDto_FlagsABankLinkedMethod(string? plaidAccountId, bool expected) =>
        Assert.Equal(expected, PaymentMethodMapping.ToDto(new PaymentMethod { Name = "Card", PlaidAccountId = plaidAccountId }).BankLinked);
}
