using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Transactions;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Tests.Transactions;

public sealed class OwnTransferPairerTests
{
    private static readonly Guid Checking = Guid.NewGuid(), Savings = Guid.NewGuid(), Other = Guid.NewGuid();

    private static Transaction Tx(decimal amount, string date, Guid? card, string flow = TransactionFlow.Transfer, bool excluded = false) =>
        new() { Id = Guid.NewGuid(), Amount = amount, Date = DateOnly.Parse(date), PaymentMethodId = card, Flow = flow, IsExcluded = excluded };

    [Fact]
    public void FindCounterpart_EqualAndOpposite_DifferentAccount_WithinFiveDays_Pairs()
    {
        var outgoing = Tx(500m, "2026-11-10", Checking);
        var incoming = Tx(-500m, "2026-11-15", Savings);

        Assert.Same(incoming, OwnTransferPairer.FindCounterpart(outgoing, [incoming]));
    }

    [Theory]
    [InlineData(-500, "2026-11-16", "different", true)]  // six days apart
    [InlineData(-499, "2026-11-11", "different", true)]  // not equal
    [InlineData(500, "2026-11-11", "different", true)]   // same direction
    [InlineData(-500, "2026-11-11", "same", true)]       // same account
    [InlineData(-500, "2026-11-11", "different", false)] // excluded leg
    public void FindCounterpart_RejectsNearMisses(double amount, string date, string account, bool notExcluded)
    {
        var outgoing = Tx(500m, "2026-11-10", Checking);
        var candidate = Tx((decimal)amount, date, account == "same" ? Checking : Savings, excluded: !notExcluded);

        Assert.Null(OwnTransferPairer.FindCounterpart(outgoing, [candidate]));
    }

    [Fact]
    public void FindCounterpart_NearestDateWins_AndOnlyTransfersCount()
    {
        var outgoing = Tx(500m, "2026-11-10", Checking);
        var far = Tx(-500m, "2026-11-14", Savings);
        var near = Tx(-500m, "2026-11-11", Other);
        var notATransfer = Tx(-500m, "2026-11-10", Savings, flow: TransactionFlow.Refund);
        var alreadyMoved = Tx(-500m, "2026-11-10", Other, flow: TransactionFlow.OwnTransfer);

        Assert.Same(near, OwnTransferPairer.FindCounterpart(outgoing, [far, notATransfer, alreadyMoved, near]));
    }

    [Fact]
    public void FindCounterpart_LegWithNoAccountOrNotATransfer_NeverPairs()
    {
        Assert.Null(OwnTransferPairer.FindCounterpart(Tx(500m, "2026-11-10", null), [Tx(-500m, "2026-11-10", Savings)]));
        Assert.Null(OwnTransferPairer.FindCounterpart(Tx(500m, "2026-11-10", Checking, flow: TransactionFlow.Spend), [Tx(-500m, "2026-11-10", Savings)]));
    }

    [Fact]
    public async Task TryPair_MarksBothLegsAsOwnTransfers()
    {
        var transactions = Substitute.For<ITransactionRepository>();
        var profileId = Guid.NewGuid();
        var outgoing = Tx(500m, "2026-11-10", Checking);
        var incoming = Tx(-500m, "2026-11-12", Savings);
        transactions.ListTransferCandidatesAsync(profileId, -500m, new DateOnly(2026, 11, 5), new DateOnly(2026, 11, 15), Arg.Any<CancellationToken>()).Returns([incoming]);

        var mirror = await new OwnTransferPairer(transactions, NullLogger<OwnTransferPairer>.Instance).TryPairAsync(profileId, outgoing, CancellationToken.None);

        Assert.Same(incoming, mirror);
        await transactions.Received(1).SetFlowAsync(outgoing.Id, TransactionFlow.OwnTransfer, Arg.Any<CancellationToken>());
        await transactions.Received(1).SetFlowAsync(incoming.Id, TransactionFlow.OwnTransfer, Arg.Any<CancellationToken>());
        Assert.Equal(TransactionFlow.OwnTransfer, outgoing.Flow);
    }

    [Fact]
    public async Task TryPair_NoMirror_ChangesNothing()
    {
        var transactions = Substitute.For<ITransactionRepository>();
        transactions.ListTransferCandidatesAsync(Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns([]);
        var outgoing = Tx(500m, "2026-11-10", Checking);

        Assert.Null(await new OwnTransferPairer(transactions, NullLogger<OwnTransferPairer>.Instance).TryPairAsync(Guid.NewGuid(), outgoing, CancellationToken.None));
        await transactions.DidNotReceive().SetFlowAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
