using WellSpent.Application.TransferSuggestions;
using WellSpent.Domain.Entities;
using Xunit;

namespace WellSpent.Application.Tests.TransferSuggestions;

public class TransferSuggestionDetectorTests
{
    private static Transaction Tx(decimal amount, string name, int day, Guid? account = null) =>
        new() { Id = Guid.NewGuid(), Amount = amount, Name = name, Flow = TransactionFlow.Transfer, PaymentMethodId = account ?? Guid.NewGuid(), Date = new DateOnly(2026, 10, day) };

    [Fact]
    public void AnInAndOutOfTheSameAmountOnTheSameAccountSameDay_IsAPair()
    {
        var account = Guid.NewGuid();
        var @in = Tx(-4321m, "TRANSFER FROM EXTERNAL BANK", 9, account);
        var @out = Tx(4321m, "TRANSFER TO BROKERAGE", 9, account);

        var drafts = TransferSuggestionDetector.Detect([@in, @out]);

        var pair = Assert.Single(drafts);
        Assert.Equal(TransferSuggestion.Pair, pair.Kind);
        Assert.Equal([@in.Id, @out.Id], pair.TransactionIds.OrderBy(i => i == @in.Id ? 0 : 1));
    }

    [Fact]
    public void ARowPairsWithItsNearestMirror_AndEachRowJoinsOnlyOnePair()
    {
        var out1 = Tx(100m, "Zelle out", 10);
        var near = Tx(-100m, "Zelle in", 11);
        var far = Tx(-100m, "Zelle in", 14);

        var drafts = TransferSuggestionDetector.Detect([out1, near, far]);

        var pair = Assert.Single(drafts, d => d.Kind == TransferSuggestion.Pair);
        Assert.Contains(near.Id, pair.TransactionIds);
        Assert.DoesNotContain(far.Id, pair.TransactionIds);
    }

    [Fact]
    public void RowsQuotingTheSameTransactionNumber_PairEvenWhenAnotherRowTiesOnDateAndAmount()
    {
        var checking = Guid.NewGuid();
        var inflow = Tx(-100m, "Online Transfer from SAV ...1413 transaction#: 31938118169", 8, checking);
        var zelle = Tx(100m, "Zelle payment to SOMEONE JPM99d5qn28k", 8, checking);
        var savingsOut = Tx(100m, "Online Transfer to CHK ...2638 transaction#: 31938118169", 8);

        // The unrelated Zelle row sorts first by id, so only the shared reference can save the pairing.
        zelle.Id = new Guid("00000000-0000-0000-0000-000000000001");
        savingsOut.Id = new Guid("ffffffff-0000-0000-0000-000000000002");
        inflow.Id = new Guid("ffffffff-0000-0000-0000-000000000003");

        var pair = Assert.Single(TransferSuggestionDetector.Detect([inflow, zelle, savingsOut]), d => d.Kind == TransferSuggestion.Pair);

        Assert.Equal(new[] { inflow.Id, savingsOut.Id }.Order(), pair.TransactionIds.Order());
    }

    [Fact]
    public void WhenEverythingElseTies_TwoDifferentAccountsPairBeforeOneAccountWithItself()
    {
        var checking = Guid.NewGuid();
        var inflow = Tx(-100m, "Transfer in", 8, checking);
        var sameAccountOut = Tx(100m, "Card payment", 8, checking);
        var otherAccountOut = Tx(100m, "Transfer out", 8);
        sameAccountOut.Id = new Guid("00000000-0000-0000-0000-000000000001");
        otherAccountOut.Id = new Guid("ffffffff-0000-0000-0000-000000000002");

        var pair = Assert.Single(TransferSuggestionDetector.Detect([inflow, sameAccountOut, otherAccountOut]), d => d.Kind == TransferSuggestion.Pair);

        Assert.Contains(otherAccountOut.Id, pair.TransactionIds);
    }

    [Fact]
    public void RowsMoreThanFiveDaysApart_AreNotAPair()
    {
        var drafts = TransferSuggestionDetector.Detect([Tx(700m, "out", 1), Tx(-700m, "in", 8)]);

        Assert.DoesNotContain(drafts, d => d.Kind == TransferSuggestion.Pair);
    }

    [Fact]
    public void ManySmallTransfersWithOneDescription_BecomeOneGroupOnceTheyAddUp()
    {
        var rows = Enumerable.Range(1, 8).Select(i => Tx(-80m, $"Transfer from savings ...{1000 + i} ref", i)).ToList();

        var group = Assert.Single(TransferSuggestionDetector.Detect(rows));

        Assert.Equal((TransferSuggestion.Group, "in"), (group.Kind, group.Direction));
        Assert.Equal(8, group.TransactionIds.Count);
    }

    [Fact]
    public void SmallGroupsUnderTheFloor_AreNeverAsked()
    {
        var zelles = Enumerable.Range(1, 5).Select(i => Tx(30m, $"Zelle payment to Person {i}", i)).ToList();

        Assert.Empty(TransferSuggestionDetector.Detect(zelles));
    }

    [Fact]
    public void OneBigRow_IsAskedEvenAloneInItsGroup()
    {
        var group = Assert.Single(TransferSuggestionDetector.Detect([Tx(-1250m, "Zelle payment from Someone", 21)]));

        Assert.Equal("in", group.Direction);
    }

    [Fact]
    public void InAndOutWithTheSameDescription_AreSeparateGroups()
    {
        var drafts = TransferSuggestionDetector.Detect([Tx(-600m, "Transfer", 1), Tx(900m, "Transfer", 20)]);

        Assert.Equal(["in", "out"], drafts.Select(d => d.Direction).OrderBy(d => d));
    }

    [Theory]
    [InlineData("Transfer from savings ...1234 ref", "Transfer from savings ...9999 ref")]
    [InlineData("ZELLE 123", "zelle 456")]
    public void DescriptionsThatDifferOnlyInNumbersAndCase_AreTheSame(string a, string b) =>
        Assert.Equal(TransferSuggestionDetector.Normalize(a), TransferSuggestionDetector.Normalize(b));
}
