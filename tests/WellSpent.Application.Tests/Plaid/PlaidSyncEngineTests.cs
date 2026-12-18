using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.TransferSuggestions;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Configuration;
using WellSpent.Application.Notifications;
using WellSpent.Application.Plaid;
using WellSpent.Application.Tests.Budgets;
using WellSpent.Application.Transactions;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Tests.Plaid;

/// <summary>Mirrors a representative subset of internal/service/plaid_sync_test.go's TestSyncItem_*/TestSyncAll_*/TestSyncProfile_* suite.</summary>
public sealed class PlaidSyncEngineTests
{
    private readonly IPlaidItemRepository _items = Substitute.For<IPlaidItemRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IBudgetProfileRepository _budgets = Substitute.For<IBudgetProfileRepository>();
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly IFixedExpenseRepository _fixedExpenses = Substitute.For<IFixedExpenseRepository>();
    private readonly ITransactionReviewRepository _reviews = Substitute.For<ITransactionReviewRepository>();
    private readonly IPlaidClient _plaid = Substitute.For<IPlaidClient>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();

    private NotificationDispatcher Notifications => new(
        Substitute.For<INotificationRepository>(), _budgets, _users, Substitute.For<IPushSender>(), _transactions,
        Substitute.For<IExpenseAllocationRepository>(), Substitute.For<IEmailSender>(),
        Options.Create(new AuthOptions()), NullLogger<NotificationDispatcher>.Instance);

    private bool PairingEnabled { get; set; }

    private PlaidSyncEngine CreateEngine() => new(
        _items, _users, _budgets, _transactions, _fixedExpenses, _reviews, _plaid, _crypto, Notifications,
        PaycheckTriggerFactory.Create(_budgets, _transactions, _fixedExpenses, _users),
        new OwnTransferPairer(_transactions, NullLogger<OwnTransferPairer>.Instance),
        new PlaidPaymentMethodSync(_budgets, _transactions, NullLogger<PlaidPaymentMethodSync>.Instance),
        new TransferSuggestionService(null!, Substitute.For<ITransferSuggestionRepository>(), null!, NullLogger<TransferSuggestionService>.Instance),
        Options.Create(new AuthOptions { EncryptionKey = "test-key", OwnTransferPairingEnabled = PairingEnabled }),
        NullLogger<PlaidSyncEngine>.Instance);

    private static PlaidItem NewItem(Guid profileId) =>
        new() { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), BudgetProfileId = profileId, AccessToken = "encrypted", ItemId = "item-1" };

    /// <summary>Wires every dependency to a harmless default — individual tests override only what they need.</summary>
    private void SetUpDefaults(PlaidItem item, string plan = "pro", DateTimeOffset? ownerLastActive = null)
    {
        _users.GetByIdAsync(item.UserId, Arg.Any<CancellationToken>())
            .Returns(new User { Id = item.UserId, Email = "owner@example.com", Plan = plan, LastActiveAt = ownerLastActive });
        _transactions.ListSystemCategoriesAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<string, int>());
        _crypto.Decrypt("encrypted", "test-key").Returns("real-access-token");
        // AutoUpdatePlannedAmount=false sidesteps template-sync, covered separately in B5 batch 5.
        _budgets.GetByIdAsync(item.BudgetProfileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = item.BudgetProfileId, UserId = item.UserId, Name = "x", Cycle = "monthly", AutoUpdatePlannedAmount = false });
        _fixedExpenses.ListAsync(item.BudgetProfileId, Arg.Any<CancellationToken>()).Returns([]);
        _reviews.ListAliasesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _transactions.GetTransactionByPlaidIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((Transaction?)null);
        _transactions.ExistsTransactionByPlaidIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);
        _transactions.GetPaymentMethodByPlaidAccountIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((PaymentMethod?)null);
        _items.UpdateSyncAsync(item.Id, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(item);
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                var tx = (Transaction)info[0];
                tx.Id = Guid.NewGuid();
                return Task.FromResult(tx);
            });
    }

    private static PlaidImportedTransaction Tx(string plaidId, string name, decimal amount, DateOnly date, string accountId = "", string pendingId = "") =>
        new(plaidId, accountId, name, amount, date, "", "", "", "", pendingId);

    [Fact]
    public async Task CursorPersistFailure_SurfacesAsError()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([], [], [], "new-cursor"));
        _items.UpdateSyncAsync(item.Id, "new-cursor", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PlaidItem>(new Exception("connection reset")));

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.NotNull(result.Error);
    }

    private static BudgetPeriod OpenPeriod(Guid profileId)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        return new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = profileId, StartDate = today.AddDays(-10), EndDate = today.AddDays(10) };
    }

    [Fact]
    public async Task CleanSync_AdvancesCursor()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([], [], [], "new-cursor"));

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Null(result.Error);
        await _items.Received(1).UpdateSyncAsync(item.Id, "new-cursor", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InsertFailure_HoldsCursorSoPlaidRedeliversTheRow()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var today = DateOnly.FromDateTime(DateTime.Today);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("p1", "Coffee", 4m, today)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(OpenPeriod(item.BudgetProfileId));
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Transaction>(new TimeoutException("connect timed out")));

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.NotNull(result.Error);
        await _items.DidNotReceive().UpdateSyncAsync(item.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ImportedRow_RecordsTheLinkThatDeliveredIt()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var today = DateOnly.FromDateTime(DateTime.Today);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("p1", "Coffee", 4m, today)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(OpenPeriod(item.BudgetProfileId));

        await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        await _transactions.Received(1).CreateTransactionAsync(
            Arg.Is<Transaction>(t => t.PlaidTransactionId == "p1" && t.PlaidItemId == item.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SettledPendingRepoint_PassesTheDeliveringLink()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var today = DateOnly.FromDateTime(DateTime.Today);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("settled", "Coffee", 4m, today, pendingId: "pending")], [], [], "new-cursor"));
        _transactions.GetTransactionByPlaidIdAsync("pending", Arg.Any<CancellationToken>()).Returns(new Transaction { Id = Guid.NewGuid(), Amount = 4m });
        _transactions.RepointTransactionPlaidIdAsync("pending", "settled", Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), item.Id, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = Guid.NewGuid(), Amount = 4m });

        await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        await _transactions.Received(1).RepointTransactionPlaidIdAsync(
            "pending", "settled", Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), item.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateFailure_HoldsCursor()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([], [Tx("p1", "Coffee", 4m, DateOnly.FromDateTime(DateTime.Today))], [], "new-cursor"));
        _transactions.UpdateTransactionFromPlaidAsync("p1", Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new TimeoutException("connect timed out")));

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.NotNull(result.Error);
        await _items.DidNotReceive().UpdateSyncAsync(item.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteFailure_HoldsCursor()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([], [], ["gone-1"], "new-cursor"));
        _transactions.DeleteTransactionByPlaidIdAsync("gone-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new TimeoutException("connect timed out")));

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.NotNull(result.Error);
        await _items.DidNotReceive().UpdateSyncAsync(item.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SettleRepointFailure_HoldsCursor()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var today = DateOnly.FromDateTime(DateTime.Today);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("settled", "Coffee", 4m, today, pendingId: "pending")], [], [], "new-cursor"));
        _transactions.GetTransactionByPlaidIdAsync("pending", Arg.Any<CancellationToken>()).Returns(new Transaction { Id = Guid.NewGuid() });
        _transactions.RepointTransactionPlaidIdAsync("pending", "settled", Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Transaction>(new TimeoutException("connect timed out")));

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.NotNull(result.Error);
        await _items.DidNotReceive().UpdateSyncAsync(item.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AutoConfirmedMatch_ExcludesInsteadOfDeleting()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var periodId = Guid.NewGuid();
        var feId = Guid.NewGuid();
        var unpaidTxId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var period = new BudgetPeriod { Id = periodId, BudgetProfileId = item.BudgetProfileId, StartDate = today.AddDays(-10), EndDate = today.AddDays(10) };

        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("plaid-tx-1", "Patreon", 15.00m, today)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(period);
        _fixedExpenses.ListAsync(item.BudgetProfileId, Arg.Any<CancellationToken>())
            .Returns([new FixedExpense { Id = feId, BudgetProfileId = item.BudgetProfileId, Name = "Creator Support", PlannedAmount = 15.00m }]);
        _reviews.ListAliasesAsync(feId, Arg.Any<CancellationToken>()).Returns(["Patreon"]);
        _fixedExpenses.GetUnpaidTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = unpaidTxId, BudgetPeriodId = periodId, PlannedAmount = 15.00m, Amount = 15.00m });

        Guid markedPaidId = Guid.Empty;
        _transactions.MarkTransactionAsPaidAsync(Arg.Any<Guid>(), periodId, 15.00m, today, Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                markedPaidId = (Guid)info[0];
                return Task.FromResult(new Transaction { Id = markedPaidId, BudgetPeriodId = periodId });
            });

        var reviewId = Guid.NewGuid();
        Guid reviewTransactionId = Guid.Empty, reviewMatchedId = Guid.Empty;
        _reviews.UpsertAsync(periodId, Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                reviewTransactionId = (Guid)info[1];
                reviewMatchedId = (Guid)info[2];
                return Task.FromResult(new TransactionReview { Id = reviewId, BudgetPeriodId = periodId, TransactionId = reviewTransactionId, MatchedTransactionId = reviewMatchedId });
            });

        string? confirmedStatus = null;
        _reviews.UpdateStatusAsync(reviewId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                confirmedStatus = (string)info[1];
                return Task.CompletedTask;
            });

        Guid excludedId = Guid.Empty;
        bool excludedFlag = false;
        _transactions.SetTransactionExcludedAsync(Arg.Any<Guid>(), periodId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                excludedId = (Guid)info[0];
                excludedFlag = (bool)info[2];
                return Task.FromResult(new Transaction { Id = excludedId, IsExcluded = excludedFlag });
            });

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(unpaidTxId, markedPaidId);
        Assert.Equal(reviewTransactionId, excludedId);
        Assert.True(excludedFlag);
        Assert.Equal(unpaidTxId, reviewMatchedId);
        Assert.Equal("confirmed", confirmedStatus);
        Assert.Equal(1, result.AutoConfirmed);
        await _transactions.DidNotReceive().DeleteTransactionByPlaidIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HighConfidenceMatch_AgainstAlreadyPaidTransaction_ConfirmsWithoutMarkingPaidAgain()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var periodId = Guid.NewGuid();
        var feId = Guid.NewGuid();
        var matchedTxId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var period = new BudgetPeriod { Id = periodId, BudgetProfileId = item.BudgetProfileId, StartDate = today.AddDays(-10), EndDate = today.AddDays(10) };

        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("plaid-tx-1", "Patreon", 15.00m, today)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(period);
        _fixedExpenses.ListAsync(item.BudgetProfileId, Arg.Any<CancellationToken>())
            .Returns([new FixedExpense { Id = feId, BudgetProfileId = item.BudgetProfileId, Name = "Creator Support", PlannedAmount = 15.00m }]);
        _reviews.ListAliasesAsync(feId, Arg.Any<CancellationToken>()).Returns(["Patreon"]);
        // No unpaid transaction — the bill was already marked paid by hand before this import arrived (issue #90).
        _fixedExpenses.GetUnpaidTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>()).Returns((Transaction?)null);
        _fixedExpenses.GetTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = matchedTxId, BudgetPeriodId = periodId, PlannedAmount = 15.00m, Amount = 15.00m, IsPaid = true });

        var reviewId = Guid.NewGuid();
        _reviews.UpsertAsync(periodId, Arg.Any<Guid>(), matchedTxId, Arg.Any<decimal>(), Arg.Any<CancellationToken>())
            .Returns(info => Task.FromResult(new TransactionReview { Id = reviewId, BudgetPeriodId = periodId, TransactionId = (Guid)info[1], MatchedTransactionId = matchedTxId }));
        _reviews.ListByMatchedTransactionIdAsync(matchedTxId, Arg.Any<CancellationToken>()).Returns([]);
        _transactions.GetTransactionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                var id = (Guid)info[0];
                return Task.FromResult(id == matchedTxId
                    ? new Transaction { Id = matchedTxId, BudgetPeriodId = periodId, IsPaid = true }
                    : new Transaction { Id = id, Name = "Patreon", Amount = 15.00m });
            });

        Guid excludedId = Guid.Empty;
        bool excludedFlag = false;
        _transactions.SetTransactionExcludedAsync(Arg.Any<Guid>(), periodId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                excludedId = (Guid)info[0];
                excludedFlag = (bool)info[2];
                return Task.FromResult(new Transaction { Id = excludedId, IsExcluded = excludedFlag });
            });

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(1, result.AutoConfirmed);
        Assert.Equal(0, result.Queued);
        Assert.True(excludedFlag);
        await _transactions.DidNotReceive().MarkTransactionAsPaidAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
        await _reviews.Received(1).UpdateStatusAsync(reviewId, "confirmed", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconciledBill_IsNeverQueuedAgainst_AndTheImportStaysPlain()
    {
        // An occurrence with a CONFIRMED match from one transaction is out of the running: a second payment
        // must neither auto-confirm into it nor be queued as a review that would sum into it when confirmed.
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var periodId = Guid.NewGuid();
        var feId = Guid.NewGuid();
        var matchedTxId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var period = new BudgetPeriod { Id = periodId, BudgetProfileId = item.BudgetProfileId, StartDate = today.AddDays(-10), EndDate = today.AddDays(10) };

        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("plaid-tx-2", "Patreon", 15.00m, today)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(period);
        _fixedExpenses.ListAsync(item.BudgetProfileId, Arg.Any<CancellationToken>())
            .Returns([new FixedExpense { Id = feId, BudgetProfileId = item.BudgetProfileId, Name = "Creator Support", PlannedAmount = 15.00m }]);
        _reviews.ListAliasesAsync(feId, Arg.Any<CancellationToken>()).Returns(["Patreon"]);
        _fixedExpenses.GetUnpaidTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>()).Returns((Transaction?)null);
        _fixedExpenses.GetTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = matchedTxId, BudgetPeriodId = periodId, PlannedAmount = 15.00m, Amount = 15.00m, IsPaid = true });
        _reviews.ListByMatchedTransactionIdAsync(matchedTxId, Arg.Any<CancellationToken>())
            .Returns([new TransactionReview { Id = Guid.NewGuid(), BudgetPeriodId = periodId, TransactionId = Guid.NewGuid(), MatchedTransactionId = matchedTxId, Status = "confirmed" }]);

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(0, result.Queued);
        Assert.Equal(0, result.AutoConfirmed);
        await _reviews.DidNotReceive().UpsertAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<CancellationToken>());
        await _transactions.DidNotReceive().MarkTransactionAsPaidAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReconciledBill_FallsBackToASiblingBillWithTheSameAlias()
    {
        // Mortgage 1 / Mortgage 2: same bank alias. The second payment fits Mortgage 2's amount, but that bill
        // is already reconciled, so it is offered against Mortgage 1's unpaid row instead.
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var periodId = Guid.NewGuid();
        var reconciledFeId = Guid.NewGuid();
        var siblingFeId = Guid.NewGuid();
        var reconciledTxId = Guid.NewGuid();
        var siblingTxId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var period = new BudgetPeriod { Id = periodId, BudgetProfileId = item.BudgetProfileId, StartDate = today.AddDays(-10), EndDate = today.AddDays(10) };

        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("plaid-tx-2", "Chase Mortgage Loan", 2660.56m, today)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(period);
        _fixedExpenses.ListAsync(item.BudgetProfileId, Arg.Any<CancellationToken>())
            .Returns([
                new FixedExpense { Id = reconciledFeId, BudgetProfileId = item.BudgetProfileId, Name = "Mortgage 2", PlannedAmount = 2660.55m },
                new FixedExpense { Id = siblingFeId, BudgetProfileId = item.BudgetProfileId, Name = "Mortgage 1", PlannedAmount = 2562.90m }
            ]);
        _reviews.ListAliasesAsync(reconciledFeId, Arg.Any<CancellationToken>()).Returns(["Chase Mortgage Loan"]);
        _reviews.ListAliasesAsync(siblingFeId, Arg.Any<CancellationToken>()).Returns(["Chase Mortgage Loan"]);
        _fixedExpenses.GetUnpaidTransactionInPeriodAsync(reconciledFeId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>()).Returns((Transaction?)null);
        _fixedExpenses.GetTransactionInPeriodAsync(reconciledFeId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = reconciledTxId, BudgetPeriodId = periodId, PlannedAmount = 2660.55m, Amount = 2660.55m, IsPaid = true });
        _reviews.ListByMatchedTransactionIdAsync(reconciledTxId, Arg.Any<CancellationToken>())
            .Returns([new TransactionReview { Id = Guid.NewGuid(), BudgetPeriodId = periodId, TransactionId = Guid.NewGuid(), MatchedTransactionId = reconciledTxId, Status = "confirmed" }]);
        _fixedExpenses.GetUnpaidTransactionInPeriodAsync(siblingFeId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = siblingTxId, BudgetPeriodId = periodId, PlannedAmount = 2562.90m });

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(1, result.Queued);
        await _reviews.Received(1).UpsertAsync(periodId, Arg.Any<Guid>(), siblingTxId, Arg.Any<decimal>(), Arg.Any<CancellationToken>());
        await _reviews.DidNotReceive().UpsertAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), reconciledTxId, Arg.Any<decimal>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueuesForReview_AgainstAlreadyPaidTransaction_WhenNoUnpaidOneExists()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var periodId = Guid.NewGuid();
        var feId = Guid.NewGuid();
        var paidTxId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var period = new BudgetPeriod { Id = periodId, BudgetProfileId = item.BudgetProfileId, StartDate = today.AddDays(-10), EndDate = today.AddDays(10) };

        var catId = 5;
        var pmId = Guid.NewGuid();
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("plaid-tx-1", "Amex Renewal Membership", 150.00m, today, accountId: "acct-1")], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(period);
        _transactions.GetPaymentMethodByPlaidAccountIdAsync("acct-1", Arg.Any<CancellationToken>())
            .Returns(new PaymentMethod { Id = pmId, Name = "Amex" });
        _fixedExpenses.ListAsync(item.BudgetProfileId, Arg.Any<CancellationToken>())
            .Returns([new FixedExpense { Id = feId, BudgetProfileId = item.BudgetProfileId, Name = "Renewal Membership", PlannedAmount = 150.00m, PaymentMethodId = pmId, CategoryId = catId }]);
        // No unpaid transaction — fall back to the already-paid one instead of giving up (issue #90).
        _fixedExpenses.GetUnpaidTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>()).Returns((Transaction?)null);
        _fixedExpenses.GetTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = paidTxId, BudgetPeriodId = periodId, PlannedAmount = 150.00m, Amount = 150.00m, IsPaid = true });

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(1, result.Queued);
        Assert.Equal(0, result.AutoConfirmed);
        await _reviews.Received(1).UpsertAsync(periodId, Arg.Any<Guid>(), paidTxId, Arg.Any<decimal>(), Arg.Any<CancellationToken>());
        await _transactions.DidNotReceive().MarkTransactionAsPaidAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    private async Task<ItemSyncResult> ImportAgainstWaterBill(PlaidImportedTransaction row)
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var periodId = Guid.NewGuid();
        var feId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.Today);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([row], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = item.BudgetProfileId, StartDate = today.AddDays(-10), EndDate = today.AddDays(10) });
        _fixedExpenses.ListAsync(item.BudgetProfileId, Arg.Any<CancellationToken>())
            .Returns([new FixedExpense { Id = feId, BudgetProfileId = item.BudgetProfileId, Name = "Water", PlannedAmount = 59.99m }]);
        _reviews.ListAliasesAsync(feId, Arg.Any<CancellationToken>()).Returns(["NEW JERSEY - AME PAYMENT PPD ID: 7221546642"]);
        _fixedExpenses.GetUnpaidTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = Guid.NewGuid(), BudgetPeriodId = periodId, PlannedAmount = 59.99m, Amount = 59.99m });
        return await CreateEngine().SyncItemAsync(item, CancellationToken.None);
    }

    [Fact]
    public async Task CardPayment_IsNeverPairedWithABill_EvenWhenTheAmountAndAnAliasWordFit()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var card = new PlaidImportedTransaction("citi-1", "", "CITI CARD ONLINE PAYMENT 422198282349865 WEB ID: CITICTP", 60.91m, today, "LOAN_PAYMENTS", "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT", "", "", "");

        var result = await ImportAgainstWaterBill(card);

        Assert.Equal(1, result.Imported);
        Assert.Equal(0, result.AutoConfirmed);
        Assert.Equal(0, result.Queued);
        await _transactions.DidNotReceive().MarkTransactionAsPaidAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
        await _reviews.DidNotReceive().UpsertAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SavedAliasHit_WithADriftedAmount_IsQueuedForReviewNotAutoConfirmed()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);

        var result = await ImportAgainstWaterBill(Tx("nj-1", "New Jersey American Water", 94.41m, today));

        Assert.Equal(1, result.Queued);
        Assert.Equal(0, result.AutoConfirmed);
        await _transactions.DidNotReceive().MarkTransactionAsPaidAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueuesForReview_WhenScoreMeetsThresholdWithoutAliasAndAmount()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var periodId = Guid.NewGuid();
        var feId = Guid.NewGuid();
        var unpaidTxId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var period = new BudgetPeriod { Id = periodId, BudgetProfileId = item.BudgetProfileId, StartDate = today.AddDays(-10), EndDate = today.AddDays(10) };

        // Name+pm+category = 60, below auto-confirm — add the amount to clear the queue threshold of 80.
        var catId = 5;
        var pmId = Guid.NewGuid();
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("plaid-tx-1", "Amex Renewal Membership", 150.00m, today, accountId: "acct-1")], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(period);
        _transactions.GetPaymentMethodByPlaidAccountIdAsync("acct-1", Arg.Any<CancellationToken>())
            .Returns(new PaymentMethod { Id = pmId, Name = "Amex" });
        _fixedExpenses.ListAsync(item.BudgetProfileId, Arg.Any<CancellationToken>())
            .Returns([new FixedExpense { Id = feId, BudgetProfileId = item.BudgetProfileId, Name = "Renewal Membership", PlannedAmount = 150.00m, PaymentMethodId = pmId, CategoryId = catId }]);
        _fixedExpenses.GetUnpaidTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = unpaidTxId, BudgetPeriodId = periodId, PlannedAmount = 150.00m, Amount = 150.00m });

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(1, result.Queued);
        Assert.Equal(0, result.AutoConfirmed);
        await _reviews.Received(1).UpsertAsync(periodId, Arg.Any<Guid>(), unpaidTxId, Arg.Any<decimal>(), Arg.Any<CancellationToken>());
        await _transactions.DidNotReceive().MarkTransactionAsPaidAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SkipsNoPeriod()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("plaid-tx-1", "Mystery", 10.00m, DateOnly.FromDateTime(DateTime.Today))], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns((BudgetPeriod?)null);

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(1, result.SkippedNoPeriod);
        Assert.Equal(0, result.Imported);
        await _transactions.DidNotReceive().CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SkipsDuplicateAlreadyImported()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var periodId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.Today);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("plaid-tx-1", "Already There", 10.00m, today)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = item.BudgetProfileId, StartDate = today.AddDays(-5), EndDate = today.AddDays(5) });
        _transactions.ExistsTransactionByPlaidIdAsync("plaid-tx-1", Arg.Any<CancellationToken>()).Returns(true);

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(1, result.SkippedDuplicate);
        Assert.Equal(0, result.Imported);
        await _transactions.DidNotReceive().CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>());
    }

    private async Task<ItemSyncResult> FirstImportOf(string existingName, string cursor, int otherRows = 0, decimal existingAmount = 4m)
    {
        var item = NewItem(Guid.NewGuid());
        item.Cursor = cursor;
        SetUpDefaults(item);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var pmId = Guid.NewGuid();
        _plaid.SyncTransactionsAsync("real-access-token", cursor, Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("new-id", "Coffee", 4m, today, accountId: "acct-1"),
                .. Enumerable.Range(0, otherRows).Select(i => Tx($"other-{i}", $"Other {i}", 1m, today))], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(OpenPeriod(item.BudgetProfileId));
        _transactions.GetPaymentMethodByPlaidAccountIdAsync("acct-1", Arg.Any<CancellationToken>()).Returns(new PaymentMethod { Id = pmId, Name = "Checking" });
        _transactions.ListPlaidRowKeysAsync(pmId, Arg.Any<CancellationToken>())
            .Returns([new PlaidRowKey("old-id", today, existingAmount, existingName)]);
        return await CreateEngine().SyncItemAsync(item, CancellationToken.None);
    }

    private async Task<ItemSyncResult> ImportCoffeeOn(PaymentMethod method)
    {
        var item = NewItem(Guid.NewGuid());
        item.Cursor = "existing-cursor";
        SetUpDefaults(item);
        var today = DateOnly.FromDateTime(DateTime.Today);
        _plaid.SyncTransactionsAsync("real-access-token", "existing-cursor", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("new-id", "Coffee", 4m, today, accountId: "acct-1")], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(OpenPeriod(item.BudgetProfileId));
        _transactions.GetPaymentMethodByPlaidAccountIdAsync("acct-1", Arg.Any<CancellationToken>()).Returns(method);
        return await CreateEngine().SyncItemAsync(item, CancellationToken.None);
    }

    [Fact]
    public async Task ImportCounts_AreReportedUnderTheAccountAlias()
    {
        var result = await ImportCoffeeOn(new PaymentMethod { Id = Guid.NewGuid(), Name = "Checking", Alias = "Joint" });

        Assert.Equal([new AccountImport("Joint", 1)], result.ByAccount);
    }

    [Fact]
    public async Task ImportCounts_FallBackToTheAccountName_WhenThereIsNoAlias()
    {
        var result = await ImportCoffeeOn(new PaymentMethod { Id = Guid.NewGuid(), Name = "Checking", Alias = "" });

        Assert.Equal([new AccountImport("Checking", 1)], result.ByAccount);
    }

    [Fact]
    public async Task FirstImport_SkipsHistoryAlreadyOnTheAccountUnderAnotherLink()
    {
        var result = await FirstImportOf("Coffee", cursor: "");

        Assert.Equal(1, result.SkippedDuplicate);
        Assert.Equal(0, result.Imported);
        await _transactions.DidNotReceive().CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FirstImport_ImportsRowsThatAreNotOnTheAccount()
    {
        var result = await FirstImportOf("Something else", cursor: "", existingAmount: 5m);

        Assert.Equal(1, result.Imported);
    }

    [Fact]
    public async Task LaterSync_NeverMatchesByPurchase()
    {
        var result = await FirstImportOf("Coffee", cursor: "existing-cursor");

        Assert.Equal(1, result.Imported);
        await _transactions.DidNotReceive().ListPlaidRowKeysAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LargeBatchOnAnExistingCursor_StillSkipsHistoryAlreadyOnTheAccount()
    {
        var result = await FirstImportOf("Coffee", cursor: "existing-cursor", otherRows: 30);

        Assert.Equal(1, result.SkippedDuplicate);
        Assert.Equal(30, result.Imported);
    }

    [Fact]
    public async Task OwnerAwayForAMonth_PausesTheirConnection_AndSaysSo()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item, ownerLastActive: DateTimeOffset.UtcNow.AddDays(-31));

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.True(result.SkippedInactive);
        Assert.Null(result.Error);
        await _plaid.DidNotReceive().SyncTransactionsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(29)]    // used the app within the month
    [InlineData(null)]  // never recorded: unknown activity never pauses
    public async Task OwnerRecentlyActiveOrUnknown_Syncs(int? daysAgo)
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item, ownerLastActive: daysAgo is { } d ? DateTimeOffset.UtcNow.AddDays(-d) : null);
        _plaid.SyncTransactionsAsync("real-access-token", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new PlaidSyncResult([], [], [], "c"));

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.False(result.SkippedInactive);
        await _plaid.Received().SyncTransactionsAsync("real-access-token", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SkipsUnentitledOwner_ReportsRatherThanSwallows()
    {
        var item = NewItem(Guid.NewGuid());
        item.InstitutionName = "Chase";
        SetUpDefaults(item, plan: "free");

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        // Must be reported, not a silent skip (a prior version of this bug sat unsynced for weeks).
        Assert.True(result.SkippedUnentitled, "a free-tier owner's connection must be reported, not silently skipped");
        Assert.Null(result.Error);
        Assert.Equal("Chase", result.InstitutionName);
        await _plaid.DidNotReceive().SyncTransactionsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PendingTransactionSettles_ConfirmedReview_RepointsAndUpdatesPaidAmount()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var periodId = Guid.NewGuid();
        var existingTxId = Guid.NewGuid();
        var matchedTxId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.Today);
        const string pendingPlaidId = "plaid-tx-pending";
        const string settledPlaidId = "plaid-tx-settled";

        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx(settledPlaidId, "Coffee Shop", 17.50m, today, pendingId: pendingPlaidId)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = item.BudgetProfileId, StartDate = today.AddDays(-5), EndDate = today.AddDays(5) });
        _transactions.GetTransactionByPlaidIdAsync(pendingPlaidId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = existingTxId, Amount = 15.00m });

        bool repointCalled = false;
        _transactions.RepointTransactionPlaidIdAsync(pendingPlaidId, settledPlaidId, Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                repointCalled = true;
                return Task.FromResult(new Transaction { Id = existingTxId, Amount = 17.50m });
            });

        _reviews.GetByTransactionIdAsync(existingTxId, Arg.Any<CancellationToken>())
            .Returns(new TransactionReview { Status = "confirmed", TransactionId = existingTxId, MatchedTransactionId = matchedTxId });
        _transactions.GetTransactionAsync(matchedTxId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = matchedTxId, BudgetPeriodId = periodId, PaidDate = today });

        decimal markPaidAmount = 0;
        Guid markPaidId = Guid.Empty;
        _transactions.MarkTransactionAsPaidAsync(Arg.Any<Guid>(), periodId, Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                markPaidId = (Guid)info[0];
                markPaidAmount = (decimal)info[2];
                return Task.FromResult(new Transaction { Id = markPaidId });
            });

        // No fixed expenses to score against — this transaction is already settled, not a fresh import.
        _fixedExpenses.ListAsync(item.BudgetProfileId, Arg.Any<CancellationToken>()).Returns([]);

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.True(repointCalled);
        Assert.Equal(1, result.Repointed);
        Assert.Equal(matchedTxId, markPaidId);
        Assert.Equal(17.50m, markPaidAmount);
        await _transactions.DidNotReceive().ExistsTransactionByPlaidIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _transactions.DidNotReceive().CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PendingTransactionSettles_NoReview_JustRepoints()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var periodId = Guid.NewGuid();
        var existingTxId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.Today);
        const string pendingPlaidId = "plaid-tx-pending";
        const string settledPlaidId = "plaid-tx-settled";

        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx(settledPlaidId, "Coffee Shop", 17.50m, today, pendingId: pendingPlaidId)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = item.BudgetProfileId, StartDate = today.AddDays(-5), EndDate = today.AddDays(5) });
        _transactions.GetTransactionByPlaidIdAsync(pendingPlaidId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = existingTxId, Amount = 15.00m });
        _transactions.RepointTransactionPlaidIdAsync(pendingPlaidId, settledPlaidId, Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = existingTxId, Amount = 17.50m });
        _reviews.GetByTransactionIdAsync(existingTxId, Arg.Any<CancellationToken>()).Returns((TransactionReview?)null);

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(1, result.Repointed);
        await _transactions.DidNotReceive().MarkTransactionAsPaidAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ModifiedAndRemoved_UpdateAndDelete()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([], [Tx("plaid-mod-1", "Updated Name", 25.00m, DateOnly.FromDateTime(DateTime.Today))], ["plaid-removed-1"], "new-cursor"));

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(1, result.Modified);
        Assert.Equal(1, result.Removed);
        await _transactions.Received(1).UpdateTransactionFromPlaidAsync("plaid-mod-1", "Updated Name", 25.00m, Arg.Any<CancellationToken>());
        await _transactions.Received(1).DeleteTransactionByPlaidIdAsync("plaid-removed-1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SyncAll_GroupsConnectionsByBudgetProfile()
    {
        var profileA = Guid.NewGuid();
        var profileB = Guid.NewGuid();
        var itemA1 = NewItem(profileA);
        var itemB1 = NewItem(profileB);
        var itemA2 = NewItem(profileA);
        foreach (var it in new[] { itemA1, itemB1, itemA2 })
        {
            SetUpDefaults(it);
        }

        _items.ListActiveForSyncAsync(Arg.Any<CancellationToken>()).Returns([itemA1, itemB1, itemA2]);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([], [], [], "new-cursor"));

        var profiles = await CreateEngine().SyncAllAsync(CancellationToken.None);

        Assert.Equal(2, profiles.Count);
        var byProfile = profiles.ToDictionary(p => p.ProfileId, p => p.Items.Count);
        Assert.Equal(2, byProfile[profileA]);
        Assert.Equal(1, byProfile[profileB]);
    }

    // ── Income period assignment: by deposit date (early-arrival funding was retired) ──

    [Fact]
    public async Task IncomeTransaction_DepositNotEarlyEnough_AssignedByRawDate()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var rawDate = new DateOnly(2026, 3, 10); // 5 days before anchor day 15, tolerance is only 3
        var rawPeriodId = Guid.NewGuid();

        _budgets.ListIncomeSourcesAsync(item.BudgetProfileId, Arg.Any<CancellationToken>())
            // AdjustForWeekends: false — see the matching comment in the "early enough" case above.
            .Returns([new IncomeSource { Id = 1, BudgetProfileId = item.BudgetProfileId, Name = "Paycheck", PaymentFrequency = "monthly", AnchorDate = new DateOnly(2025, 1, 15), EarlyArrivalToleranceDays = 3, AdjustForWeekends = false }]);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("plaid-tx-1", "ACME Payroll", 1500.00m, rawDate)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, rawDate, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = rawPeriodId, BudgetProfileId = item.BudgetProfileId, StartDate = rawDate.AddDays(-10), EndDate = rawDate.AddDays(10) });

        Transaction? created = null;
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                created = (Transaction)info[0];
                created.Id = Guid.NewGuid();
                return Task.FromResult(created);
            });

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(1, result.Imported);
        Assert.Equal(rawPeriodId, created!.BudgetPeriodId);
    }

    [Fact]
    public async Task IncomeTransaction_NoRegularIncomeSource_AssignedByRawDate()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var rawDate = new DateOnly(2026, 3, 12);
        var rawPeriodId = Guid.NewGuid();

        // Only a one-off source exists — IsRegular filters it out, so behavior must fall back untouched.
        _budgets.ListIncomeSourcesAsync(item.BudgetProfileId, Arg.Any<CancellationToken>())
            .Returns([new IncomeSource { Id = 1, BudgetProfileId = item.BudgetProfileId, Name = "Bonus", PaymentFrequency = "one_off", AnchorDate = new DateOnly(2025, 1, 15) }]);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("plaid-tx-1", "ACME Payroll", 1500.00m, rawDate)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, rawDate, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = rawPeriodId, BudgetProfileId = item.BudgetProfileId, StartDate = rawDate.AddDays(-10), EndDate = rawDate.AddDays(10) });

        Transaction? created = null;
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                created = (Transaction)info[0];
                created.Id = Guid.NewGuid();
                return Task.FromResult(created);
            });

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(1, result.Imported);
        Assert.Equal(rawPeriodId, created!.BudgetPeriodId);
    }

    [Fact]
    public async Task NonIncomeTransaction_UnaffectedByRegularIncomeSources()
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var rawDate = new DateOnly(2026, 3, 12); // would be "early" against the anchor below if this were Income
        var rawPeriodId = Guid.NewGuid();

        _budgets.ListIncomeSourcesAsync(item.BudgetProfileId, Arg.Any<CancellationToken>())
            .Returns([new IncomeSource { Id = 1, BudgetProfileId = item.BudgetProfileId, Name = "Paycheck", PaymentFrequency = "monthly", AnchorDate = new DateOnly(2025, 1, 15), EarlyArrivalToleranceDays = 10 }]);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([Tx("plaid-tx-1", "Coffee Shop", 5.00m, rawDate)], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, rawDate, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = rawPeriodId, BudgetProfileId = item.BudgetProfileId, StartDate = rawDate.AddDays(-10), EndDate = rawDate.AddDays(10) });

        Transaction? created = null;
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                created = (Transaction)info[0];
                created.Id = Guid.NewGuid();
                return Task.FromResult(created);
            });

        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);

        Assert.Equal(1, result.Imported);
        Assert.Equal(rawPeriodId, created!.BudgetPeriodId);
        await _budgets.DidNotReceive().GetPeriodByDateAsync(item.BudgetProfileId, new DateOnly(2026, 3, 15), Arg.Any<CancellationToken>());
    }

    private async Task<(int Imported, Transaction? Created)> ImportOne(PlaidImportedTransaction tx)
    {
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>()).Returns(new PlaidSyncResult([tx], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = item.BudgetProfileId, StartDate = tx.Date.AddDays(-30), EndDate = tx.Date.AddDays(30) });
        Transaction? created = null;
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(info => { created = (Transaction)info[0]; created.Id = Guid.NewGuid(); return Task.FromResult(created); });
        var result = await CreateEngine().SyncItemAsync(item, CancellationToken.None);
        return (result.Imported, created);
    }

    [Fact]
    public async Task PendingPaycheck_IsNotImported_UntilItPosts()
    {
        var authorized = new DateOnly(2026, 11, 28);
        var (imported, created) = await ImportOne(new("p1", "acct-1", "JPMORGAN CHASE B PAYROLL", -4445.11m, authorized, "INCOME", "INCOME_WAGES", "", "", "", new DateOnly(2026, 11, 30), Pending: true));

        Assert.Equal(0, imported);
        Assert.Null(created);
    }

    [Fact]
    public async Task PostedPaycheck_IsDatedByWhenTheBankPostedIt()
    {
        var (imported, created) = await ImportOne(new("p1", "acct-1", "JPMORGAN CHASE B PAYROLL", -4445.11m, new DateOnly(2026, 11, 28), "INCOME", "INCOME_WAGES", "", "", "", new DateOnly(2026, 11, 30)));

        Assert.Equal(1, imported);
        Assert.Equal(new DateOnly(2026, 11, 30), created!.Date);
        Assert.Equal(TransactionFlow.Income, created.Flow);
    }

    [Fact]
    public async Task CardPurchase_KeepsItsAuthorizedDate_EvenWhilePending()
    {
        var (imported, created) = await ImportOne(new("p1", "acct-1", "Coffee Shop", 5m, new DateOnly(2026, 11, 28), "FOOD_AND_DRINK", "FOOD_AND_DRINK_COFFEE", "", "", "", new DateOnly(2026, 11, 30), Pending: true));

        Assert.Equal(1, imported);
        Assert.Equal(new DateOnly(2026, 11, 28), created!.Date);
    }

    private async Task<Guid> ImportTransferWithMirror(bool pairingEnabled)
    {
        PairingEnabled = pairingEnabled;
        var item = NewItem(Guid.NewGuid());
        SetUpDefaults(item);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var mirrorId = Guid.NewGuid();
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([new PlaidImportedTransaction("plaid-tx-1", "acct-1", "Online Transfer to SAV", 250m, today, "TRANSFER_OUT", "TRANSFER_OUT_ACCOUNT_TRANSFER", "", "", "")], [], [], "new-cursor"));
        _budgets.GetPeriodByDateAsync(item.BudgetProfileId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = item.BudgetProfileId, StartDate = today.AddDays(-10), EndDate = today.AddDays(10) });
        _transactions.GetPaymentMethodByPlaidAccountIdAsync("acct-1", Arg.Any<CancellationToken>())
            .Returns(new PaymentMethod { Id = Guid.NewGuid(), Name = "Checking" });
        _transactions.ListTransferCandidatesAsync(item.BudgetProfileId, -250m, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns([new Transaction { Id = mirrorId, Amount = -250m, Date = today, PaymentMethodId = Guid.NewGuid(), Flow = TransactionFlow.Transfer }]);

        await CreateEngine().SyncItemAsync(item, CancellationToken.None);
        return mirrorId;
    }

    [Fact]
    public async Task TransferImport_WithAMirrorInAnotherAccount_IsPairedAsOwnTransfers_WhenEnabled()
    {
        var mirrorId = await ImportTransferWithMirror(pairingEnabled: true);

        await _transactions.Received(1).SetFlowAsync(mirrorId, TransactionFlow.OwnTransfer, Arg.Any<CancellationToken>());
        await _transactions.Received(2).SetFlowAsync(Arg.Any<Guid>(), TransactionFlow.OwnTransfer, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransferImport_LeavesTransfersAlone_WhenPairingIsOff()
    {
        await ImportTransferWithMirror(pairingEnabled: false);

        await _transactions.DidNotReceive().SetFlowAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SyncProfile_QueriesOnlyThatProfilesConnections()
    {
        var profileId = Guid.NewGuid();
        var item = NewItem(profileId);
        SetUpDefaults(item);
        Guid gotProfileId = Guid.Empty;
        _items.ListActiveForProfileSyncAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                gotProfileId = (Guid)info[0];
                return Task.FromResult(new List<PlaidItem> { item });
            });
        _plaid.SyncTransactionsAsync("real-access-token", "", Arg.Any<CancellationToken>())
            .Returns(new PlaidSyncResult([], [], [], "new-cursor"));

        var result = await CreateEngine().SyncProfileAsync(profileId, CancellationToken.None);

        Assert.Equal(profileId, gotProfileId);
        Assert.Equal(profileId, result.ProfileId);
        Assert.Single(result.Items);
    }
}
