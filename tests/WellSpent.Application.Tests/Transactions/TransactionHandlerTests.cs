using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.TransferSuggestions;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Common;
using WellSpent.Application.Configuration;
using WellSpent.Application.Notifications;
using WellSpent.Application.Tests.Budgets;
using WellSpent.Application.Transactions;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Transactions;

public sealed class TransactionHandlerTests
{
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly IFixedExpenseRepository _fixedExpenses = Substitute.For<IFixedExpenseRepository>();
    private readonly ITransactionReviewRepository _reviews = Substitute.For<ITransactionReviewRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private BudgetAccessGuard Access => new(_profiles);

    public TransactionHandlerTests()
    {
        _profiles.CategoryUsableInBudgetAsync(Arg.Any<int>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
        _profiles.PaymentMethodInBudgetAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
    }

    private NotificationDispatcher Notifications => new(
        Substitute.For<INotificationRepository>(), _profiles, _users, Substitute.For<IPushSender>(), _transactions,
        Substitute.For<IExpenseAllocationRepository>(), Substitute.For<IEmailSender>(),
        Options.Create(new AuthOptions()), NullLogger<NotificationDispatcher>.Instance);

    private TransactionService CreateCreateHandler() => new(Access, _transactions, _profiles, _fixedExpenses, _reviews, _users, Notifications, PaycheckTriggerFactory.Create(_profiles, _transactions, _fixedExpenses, _users), new TransferSuggestionService(null!, Substitute.For<ITransferSuggestionRepository>(), null!, NullLogger<TransferSuggestionService>.Instance), NullLogger<TransactionService>.Instance);

    private TransactionService CreateUpdateHandler() => new(Access, _transactions, _profiles, _fixedExpenses, _reviews, _users, Notifications, null!, null!, NullLogger<TransactionService>.Instance);

    private TransactionService CreateUnmarkHandler() => new(Access, _transactions, null!, null!, _reviews, null!, null!, null!, null!, NullLogger<TransactionService>.Instance);

    private (Guid AdminId, Guid ProfileId, Guid PeriodId) SetUpOpenPeriod()
    {
        var profileId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId, IsArchived = false, StartDate = new DateOnly(2026, 2, 1), EndDate = new DateOnly(2026, 2, 28) });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = adminId, Name = "x" });
        return (adminId, profileId, periodId);
    }

    // ── List ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task List_NonMember_ThrowsForbidden_NeverNotFound()
    {
        var (_, profileId, periodId) = SetUpOpenPeriod();
        var strangerId = Guid.NewGuid();
        _profiles.GetPersonByUserIdAsync(profileId, strangerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPerson>(new NotFoundException("budget_person", strangerId.ToString())));

        await Assert.ThrowsAsync<ForbiddenException>(() => new TransactionService(Access, _transactions, _profiles, null!, null!, null!, null!, null!, null!, null!)
            .ListTransactions(strangerId, periodId, null, null, false, CancellationToken.None));
    }

    [Fact]
    public async Task List_FocusedView_ResolvesCallerPersonId()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        _profiles.GetPersonByUserIdAsync(profileId, adminId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 7, BudgetProfileId = profileId, UserId = adminId, Role = "admin" });
        _transactions.ListTransactionsAsync(periodId, null, null, 7, Arg.Any<CancellationToken>()).Returns([]);

        await new TransactionService(Access, _transactions, _profiles, null!, null!, null!, null!, null!, null!, null!)
            .ListTransactions(adminId, periodId, null, null, true, CancellationToken.None);

        await _transactions.Received(1).ListTransactionsAsync(periodId, null, null, 7, Arg.Any<CancellationToken>());
    }

    // ── Create ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Create_FixedBackdated_Allowed()
    {
        var (adminId, _, periodId) = SetUpOpenPeriod();
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<Transaction>());

        var result = await CreateCreateHandler()
            .CreateTransaction(adminId, "Rent", new Money(10, 0), new Money(10, 0), new DateOnly(2026, 1, 1), null, periodId, null, null, null, "fixed", ct: CancellationToken.None);

        Assert.Equal("Rent", result.Name);
    }

    [Fact]
    public async Task Create_NoPeriod_IsRejected_AndNothingIsWritten()
    {
        await Assert.ThrowsAsync<AppValidationException>(() => CreateCreateHandler()
            .CreateTransaction(Guid.NewGuid(), "Orphan", new Money(5, 0), new Money(5, 0), null, null, null, null, null, null, null, ct: CancellationToken.None));

        await _transactions.DidNotReceiveWithAnyArgs().CreateTransactionAsync(default!, default);
    }

    [Fact]
    public async Task Create_CategoryNotUsableOnThisBudget_IsForbidden_AndNothingIsWritten()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        _profiles.CategoryUsableInBudgetAsync(77, profileId, adminId, Arg.Any<CancellationToken>()).Returns(false);

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateCreateHandler()
            .CreateTransaction(adminId, "x", new Money(1, 0), new Money(1, 0), null, null, periodId, 77, null, null, null, ct: CancellationToken.None));

        await _transactions.DidNotReceiveWithAnyArgs().CreateTransactionAsync(default!, default);
    }

    [Fact]
    public async Task Create_PaymentMethodFromAnotherBudget_IsForbidden_AndNothingIsWritten()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        var foreignMethod = Guid.NewGuid();
        _profiles.PaymentMethodInBudgetAsync(foreignMethod, profileId, Arg.Any<CancellationToken>()).Returns(false);

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateCreateHandler()
            .CreateTransaction(adminId, "x", new Money(1, 0), new Money(1, 0), null, null, periodId, null, foreignMethod, null, null, ct: CancellationToken.None));

        await _transactions.DidNotReceiveWithAnyArgs().CreateTransactionAsync(default!, default);
    }

    [Fact]
    public async Task Update_PeriodLessTransaction_IsForbidden_AndNothingIsWritten()
    {
        var existing = new Transaction { Id = Guid.NewGuid(), Amount = 1m, PlannedAmount = 1m, BudgetPeriodId = null };
        _transactions.GetTransactionAsync(existing.Id, Arg.Any<CancellationToken>()).Returns(existing);

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateUpdateHandler()
            .UpdateTransaction(Guid.NewGuid(), existing.Id, "x", new Money(1, 0), new Money(1, 0), null, null, null, null, null, ct: CancellationToken.None));

        await _transactions.DidNotReceiveWithAnyArgs().UpdateTransactionAsync(default!, default);
    }

    [Fact]
    public async Task Update_CategoryNotUsableOnThisBudget_IsForbidden()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        var existing = new Transaction { Id = Guid.NewGuid(), Amount = 1m, PlannedAmount = 1m, BudgetPeriodId = periodId };
        _transactions.GetTransactionAsync(existing.Id, Arg.Any<CancellationToken>()).Returns(existing);
        _profiles.CategoryUsableInBudgetAsync(77, profileId, adminId, Arg.Any<CancellationToken>()).Returns(false);

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateUpdateHandler()
            .UpdateTransaction(adminId, existing.Id, "x", new Money(1, 0), new Money(1, 0), null, 77, null, null, null, ct: CancellationToken.None));

        await _transactions.DidNotReceiveWithAnyArgs().UpdateTransactionAsync(default!, default);
    }

    [Fact]
    public async Task Delete_PeriodLessTransaction_IsForbidden_AndNothingIsDeleted()
    {
        var existing = new Transaction { Id = Guid.NewGuid(), Amount = 1m, PlannedAmount = 1m, BudgetPeriodId = null };
        _transactions.GetTransactionAsync(existing.Id, Arg.Any<CancellationToken>()).Returns(existing);

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateUpdateHandler().DeleteTransaction(Guid.NewGuid(), existing.Id, CancellationToken.None));

        await _transactions.DidNotReceiveWithAnyArgs().DeleteTransactionAsync(default, default, default);
    }

    // ── Manual match review (HOOK completed B5 batch 7) ─────────────────────

    private void SetUpManualMatchEligible(Guid profileId, Guid userId)
    {
        _profiles.GetPersonByUserIdAsync(profileId, userId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 1, BudgetProfileId = profileId, UserId = userId, Role = "admin", ManualMatchReviewEnabled = true });
        _users.GetByIdAsync(userId, Arg.Any<CancellationToken>())
            .Returns(new User { Id = userId, Email = "a@b.com", Plan = "pro" });
    }

    [Fact]
    public async Task Create_Variable_QueuesReview_WhenScoreOver80()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        SetUpManualMatchEligible(profileId, adminId);
        var feId = Guid.NewGuid();
        var unpaidId = Guid.NewGuid();
        const int catId = 9; // matching category pushes the score to 80 (amount 40 + name 20 + category 20)
        _fixedExpenses.ListAsync(profileId, Arg.Any<CancellationToken>())
            .Returns([new FixedExpense { Id = feId, BudgetProfileId = profileId, Name = "Netflix", PlannedAmount = 15.49m, CategoryId = catId }]);
        _reviews.ListAliasesAsync(feId, Arg.Any<CancellationToken>()).Returns([]);
        _reviews.GetByTransactionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((TransactionReview?)null);
        _fixedExpenses.GetUnpaidTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = unpaidId, BudgetPeriodId = periodId });
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var t = ci.Arg<Transaction>(); t.Id = Guid.NewGuid(); return t; });

        var result = await CreateCreateHandler().CreateTransaction(adminId, "Netflix", new Money(15, 490_000_000), new Money(15, 490_000_000), new DateOnly(2026, 2, 10), null, periodId, catId, null, null, "variable", ct: CancellationToken.None);

        await _reviews.Received(1).UpsertAsync(periodId, result.Id, unpaidId, 80m, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_Variable_QueuesReview_AgainstAlreadyPaidTransaction_WhenNoUnpaidOneExists()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        SetUpManualMatchEligible(profileId, adminId);
        var feId = Guid.NewGuid();
        var paidId = Guid.NewGuid();
        const int catId = 9; // matching category pushes the score to 80 (amount 40 + name 20 + category 20)
        _fixedExpenses.ListAsync(profileId, Arg.Any<CancellationToken>())
            .Returns([new FixedExpense { Id = feId, BudgetProfileId = profileId, Name = "Netflix", PlannedAmount = 15.49m, CategoryId = catId }]);
        _reviews.ListAliasesAsync(feId, Arg.Any<CancellationToken>()).Returns([]);
        _reviews.GetByTransactionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((TransactionReview?)null);
        // No unpaid transaction — the bill was already marked paid by hand before this transaction was created (issue #90).
        _fixedExpenses.GetUnpaidTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>()).Returns((Transaction?)null);
        _fixedExpenses.GetTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = paidId, BudgetPeriodId = periodId, IsPaid = true });
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var t = ci.Arg<Transaction>(); t.Id = Guid.NewGuid(); return t; });

        var result = await CreateCreateHandler().CreateTransaction(adminId, "Netflix", new Money(15, 490_000_000), new Money(15, 490_000_000), new DateOnly(2026, 2, 10), null, periodId, catId, null, null, "variable", ct: CancellationToken.None);

        await _reviews.Received(1).UpsertAsync(periodId, result.Id, paidId, 80m, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_Variable_NeverQueuesReview_AgainstAReconciledBill()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        SetUpManualMatchEligible(profileId, adminId);
        var feId = Guid.NewGuid();
        var paidId = Guid.NewGuid();
        const int catId = 9;
        _fixedExpenses.ListAsync(profileId, Arg.Any<CancellationToken>())
            .Returns([new FixedExpense { Id = feId, BudgetProfileId = profileId, Name = "Netflix", PlannedAmount = 15.49m, CategoryId = catId }]);
        _reviews.ListAliasesAsync(feId, Arg.Any<CancellationToken>()).Returns([]);
        _reviews.GetByTransactionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((TransactionReview?)null);
        _fixedExpenses.GetUnpaidTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>()).Returns((Transaction?)null);
        _fixedExpenses.GetTransactionInPeriodAsync(feId, periodId, Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = paidId, BudgetPeriodId = periodId, IsPaid = true });
        // Already settled by a confirmed payment: a second one must not be offered against it.
        _reviews.ListByMatchedTransactionIdAsync(paidId, Arg.Any<CancellationToken>())
            .Returns([new TransactionReview { Id = Guid.NewGuid(), BudgetPeriodId = periodId, TransactionId = Guid.NewGuid(), MatchedTransactionId = paidId, Status = "confirmed" }]);
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var t = ci.Arg<Transaction>(); t.Id = Guid.NewGuid(); return t; });

        await CreateCreateHandler().CreateTransaction(adminId, "Netflix", new Money(15, 490_000_000), new Money(15, 490_000_000), new DateOnly(2026, 2, 10), null, periodId, catId, null, null, "variable", ct: CancellationToken.None);

        await _reviews.DidNotReceive().UpsertAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_Variable_NoReview_WhenScoreUnder80()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        SetUpManualMatchEligible(profileId, adminId);
        _fixedExpenses.ListAsync(profileId, Arg.Any<CancellationToken>())
            .Returns([new FixedExpense { Id = Guid.NewGuid(), BudgetProfileId = profileId, Name = "Rent", PlannedAmount = 1500m }]);
        _reviews.ListAliasesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _reviews.GetByTransactionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((TransactionReview?)null);
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var t = ci.Arg<Transaction>(); t.Id = Guid.NewGuid(); return t; });

        await CreateCreateHandler().CreateTransaction(adminId, "Coffee Shop", new Money(4, 0), new Money(4, 0), new DateOnly(2026, 2, 10), null, periodId, null, null, null, "variable", ct: CancellationToken.None);

        await _reviews.DidNotReceive().UpsertAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_Fixed_NeverQueuesReview()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        SetUpManualMatchEligible(profileId, adminId);
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var t = ci.Arg<Transaction>(); t.Id = Guid.NewGuid(); return t; });

        await CreateCreateHandler().CreateTransaction(adminId, "Netflix", new Money(15, 0), new Money(15, 0), new DateOnly(2026, 2, 10), null, periodId, null, null, null, "fixed", ct: CancellationToken.None);

        await _fixedExpenses.DidNotReceive().ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_Variable_NoReview_WhenActorDisabledThePreference()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        _profiles.GetPersonByUserIdAsync(profileId, adminId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 1, BudgetProfileId = profileId, UserId = adminId, Role = "admin", ManualMatchReviewEnabled = false });
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var t = ci.Arg<Transaction>(); t.Id = Guid.NewGuid(); return t; });

        await CreateCreateHandler().CreateTransaction(adminId, "Netflix", new Money(15, 0), new Money(15, 0), new DateOnly(2026, 2, 10), null, periodId, null, null, null, "variable", ct: CancellationToken.None);

        await _fixedExpenses.DidNotReceive().ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_Variable_NoReview_WhenActorIsFreeTier()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        _profiles.GetPersonByUserIdAsync(profileId, adminId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 1, BudgetProfileId = profileId, UserId = adminId, Role = "admin", ManualMatchReviewEnabled = true });
        _users.GetByIdAsync(adminId, Arg.Any<CancellationToken>()).Returns(new User { Id = adminId, Email = "a@b.com", Plan = "free" });
        _transactions.CreateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var t = ci.Arg<Transaction>(); t.Id = Guid.NewGuid(); return t; });

        await CreateCreateHandler().CreateTransaction(adminId, "Netflix", new Money(15, 0), new Money(15, 0), new DateOnly(2026, 2, 10), null, periodId, null, null, null, "variable", ct: CancellationToken.None);

        await _fixedExpenses.DidNotReceive().ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_Variable_RemovesStalePendingReview_WhenNoLongerMatches()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        SetUpManualMatchEligible(profileId, adminId);
        var existing = new Transaction { Id = Guid.NewGuid(), Amount = 4m, PlannedAmount = 4m, BudgetPeriodId = periodId, TransactionTypeId = 2 };
        _transactions.GetTransactionAsync(existing.Id, Arg.Any<CancellationToken>()).Returns(existing);
        // The real repository returns the full persisted row — BudgetPeriodId
        // included, even though it isn't part of the editable field set — so
        // the mock must preserve it too, not just echo the submitted edit.
        _transactions.UpdateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var t = ci.Arg<Transaction>(); t.BudgetPeriodId = periodId; return t; });
        _fixedExpenses.ListAsync(profileId, Arg.Any<CancellationToken>())
            .Returns([new FixedExpense { Id = Guid.NewGuid(), BudgetProfileId = profileId, Name = "Rent", PlannedAmount = 1500m }]);
        _reviews.ListAliasesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        var staleReviewId = Guid.NewGuid();
        _reviews.GetByTransactionIdAsync(existing.Id, Arg.Any<CancellationToken>())
            .Returns(new TransactionReview { Id = staleReviewId, BudgetPeriodId = periodId, TransactionId = existing.Id, MatchedTransactionId = Guid.NewGuid(), Status = "pending" });

        await CreateUpdateHandler().UpdateTransaction(adminId, existing.Id, "Coffee Shop", new Money(4, 0), new Money(4, 0), new DateOnly(2026, 2, 10), null, null, null, "variable", ct: CancellationToken.None);

        await _reviews.Received(1).DeleteIfPendingAsync(staleReviewId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_Variable_DoesNotReopenConfirmedReview()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        SetUpManualMatchEligible(profileId, adminId);
        var existing = new Transaction { Id = Guid.NewGuid(), Amount = 4m, PlannedAmount = 4m, BudgetPeriodId = periodId, TransactionTypeId = 2 };
        _transactions.GetTransactionAsync(existing.Id, Arg.Any<CancellationToken>()).Returns(existing);
        _transactions.UpdateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var t = ci.Arg<Transaction>(); t.BudgetPeriodId = periodId; return t; });
        _reviews.GetByTransactionIdAsync(existing.Id, Arg.Any<CancellationToken>())
            .Returns(new TransactionReview { Id = Guid.NewGuid(), BudgetPeriodId = periodId, TransactionId = existing.Id, MatchedTransactionId = Guid.NewGuid(), Status = "confirmed" });

        await CreateUpdateHandler().UpdateTransaction(adminId, existing.Id, "Coffee Shop", new Money(4, 0), new Money(4, 0), new DateOnly(2026, 2, 10), null, null, null, "variable", ct: CancellationToken.None);

        await _fixedExpenses.DidNotReceive().ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _reviews.DidNotReceive().DeleteIfPendingAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    // ── Update ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Update_ArchivedPeriod_CategoryOnlyChange_Allowed()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId, IsArchived = true, StartDate = new DateOnly(2026, 2, 1), EndDate = new DateOnly(2026, 2, 28) });
        var existing = new Transaction
        {
            Id = Guid.NewGuid(), Name = "Rent", Amount = 100m, PlannedAmount = 100m,
            Date = new DateOnly(2026, 2, 5), BudgetPeriodId = periodId, CategoryId = 1,
        };
        _transactions.GetTransactionAsync(existing.Id, Arg.Any<CancellationToken>()).Returns(existing);
        _transactions.UpdateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<Transaction>());

        var result = await CreateUpdateHandler().UpdateTransaction(adminId, existing.Id, "Rent", new Money(100, 0), new Money(100, 0), new DateOnly(2026, 2, 5), 99, null, null, null, ct: CancellationToken.None);

        Assert.Equal(99, result.CategoryId);
    }

    [Fact]
    public async Task Update_ClosedPeriod_FullEditIsAllowed() // #120: closed periods stay editable
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId, IsArchived = true });
        var existing = new Transaction { Id = Guid.NewGuid(), Amount = 100m, PlannedAmount = 100m, BudgetPeriodId = periodId };
        _transactions.GetTransactionAsync(existing.Id, Arg.Any<CancellationToken>()).Returns(existing);
        _transactions.UpdateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<Transaction>());

        var result = await CreateUpdateHandler().UpdateTransaction(adminId, existing.Id, null, new Money(500, 0), new Money(500, 0), null, null, null, null, null, ct: CancellationToken.None);

        Assert.Equal(500m, result.Amount.ToDecimal());
    }

    [Fact]
    public async Task Update_CategoryZero_SavesNoCategory() // the contract's 0 = unset; storing it broke the FK
    {
        var (adminId, _, periodId) = SetUpOpenPeriod();
        var existing = new Transaction { Id = Guid.NewGuid(), Amount = -3200m, PlannedAmount = -3200m, BudgetPeriodId = periodId, Flow = TransactionFlow.Refund };
        _transactions.GetTransactionAsync(existing.Id, Arg.Any<CancellationToken>()).Returns(existing);
        _transactions.UpdateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<Transaction>());

        await CreateUpdateHandler().UpdateTransaction(adminId, existing.Id, null, new Money(-3200, 0), new Money(-3200, 0), null, 0, null, null, null, TransactionFlow.Income, CancellationToken.None);

        await _transactions.Received(1).UpdateTransactionAsync(
            Arg.Is<Transaction>(t => t.CategoryId == null && t.Flow == TransactionFlow.Income), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_PlaidImported_OnOpenPeriod_StillCategoryOnly()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        var existing = new Transaction
        {
            Id = Guid.NewGuid(), Amount = 100m, PlannedAmount = 100m, BudgetPeriodId = periodId,
            PlaidTransactionId = "plaid-tx-1", CategoryId = 1,
        };
        _transactions.GetTransactionAsync(existing.Id, Arg.Any<CancellationToken>()).Returns(existing);
        _transactions.UpdateTransactionAsync(Arg.Any<Transaction>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<Transaction>());

        var result = await CreateUpdateHandler().UpdateTransaction(adminId, existing.Id, null, new Money(100, 0), new Money(100, 0), null, 42, null, null, null, ct: CancellationToken.None);

        Assert.Equal(42, result.CategoryId);
    }

    // ── Delete ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Delete_PlaidImported_Throws()
    {
        var (adminId, _, periodId) = SetUpOpenPeriod();
        var tx = new Transaction { Id = Guid.NewGuid(), BudgetPeriodId = periodId, PlaidTransactionId = "plaid-1" };
        _transactions.GetTransactionAsync(tx.Id, Arg.Any<CancellationToken>()).Returns(tx);

        await Assert.ThrowsAsync<AppValidationException>(() => new TransactionService(Access, _transactions, null!, null!, null!, null!, null!, null!, null!, NullLogger<TransactionService>.Instance)
            .DeleteTransaction(adminId, tx.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Delete_Normal_Succeeds()
    {
        var (adminId, _, periodId) = SetUpOpenPeriod();
        var tx = new Transaction { Id = Guid.NewGuid(), BudgetPeriodId = periodId };
        _transactions.GetTransactionAsync(tx.Id, Arg.Any<CancellationToken>()).Returns(tx);

        await new TransactionService(Access, _transactions, null!, null!, null!, null!, null!, null!, null!, NullLogger<TransactionService>.Instance).DeleteTransaction(adminId, tx.Id, CancellationToken.None);

        await _transactions.Received(1).DeleteTransactionAsync(tx.Id, periodId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_RestoresImportsMatchedToIt_BeforeDeleting()
    {
        var (adminId, _, periodId) = SetUpOpenPeriod();
        var tx = new Transaction { Id = Guid.NewGuid(), BudgetPeriodId = periodId, FixedExpenseId = Guid.NewGuid() };
        _transactions.GetTransactionAsync(tx.Id, Arg.Any<CancellationToken>()).Returns(tx);

        await new TransactionService(Access, _transactions, null!, null!, null!, null!, null!, null!, null!, NullLogger<TransactionService>.Instance)
            .DeleteTransaction(adminId, tx.Id, CancellationToken.None);

        Received.InOrder(() =>
        {
            _transactions.RestoreExcludedImportsMatchedToAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == tx.Id), Arg.Any<CancellationToken>());
            _transactions.DeleteTransactionAsync(tx.Id, periodId, Arg.Any<CancellationToken>());
        });
    }

    // ── MarkAsPaid / UnmarkAsPaid / SetExcluded ──────────────────────────────

    [Fact]
    public async Task MarkAsPaid_Succeeds()
    {
        var (adminId, _, periodId) = SetUpOpenPeriod();
        var txId = Guid.NewGuid();
        _transactions.MarkTransactionAsPaidAsync(txId, periodId, 50m, new DateOnly(2026, 2, 10), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = txId, Amount = 50m, PlannedAmount = 60m, IsPaid = true, PaidDate = new DateOnly(2026, 2, 10) });

        var result = await new TransactionService(Access, _transactions, _profiles, _fixedExpenses, null!, null!, null!, null!, null!, NullLogger<TransactionService>.Instance)
            .MarkTransactionAsPaid(adminId, txId, periodId, new Money(50, 0), new DateOnly(2026, 2, 10), CancellationToken.None);

        Assert.True(result.IsPaid);
    }

    [Fact]
    public async Task MarkAsPaid_LinkedToFixedExpense_AutoUpdateOn_SyncsTemplateAmountAndDate()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        var txId = Guid.NewGuid();
        var feId = Guid.NewGuid();
        var categoryId = 7;
        var paymentMethodId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = adminId, Name = "B", Cycle = "monthly", AutoUpdatePlannedAmount = true });
        _transactions.MarkTransactionAsPaidAsync(txId, periodId, 65m, new DateOnly(2026, 2, 12), Arg.Any<CancellationToken>())
            .Returns(new Transaction
            {
                Id = txId, Amount = 65m, PlannedAmount = 60m, IsPaid = true, PaidDate = new DateOnly(2026, 2, 12),
                FixedExpenseId = feId, CategoryId = categoryId, PaymentMethodId = paymentMethodId,
            });
        _fixedExpenses.GetByIdAsync(feId, Arg.Any<CancellationToken>())
            .Returns(new FixedExpense { Id = feId, BudgetProfileId = profileId, Name = "Rent", PlannedAmount = 60m });

        await new TransactionService(Access, _transactions, _profiles, _fixedExpenses, null!, null!, null!, null!, null!, NullLogger<TransactionService>.Instance)
            .MarkTransactionAsPaid(adminId, txId, periodId, new Money(65, 0), new DateOnly(2026, 2, 12), CancellationToken.None);

        await _fixedExpenses.Received(1).UpdateFromPaymentAsync(
            feId, 65m, 12, Arg.Any<int>(), new DateOnly(2026, 2, 12), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MarkAsPaid_LinkedToFixedExpense_AutoUpdateOff_DoesNotSyncTemplate()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        var txId = Guid.NewGuid();
        var feId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = adminId, Name = "B", Cycle = "monthly", AutoUpdatePlannedAmount = false });
        _transactions.MarkTransactionAsPaidAsync(txId, periodId, 65m, new DateOnly(2026, 2, 12), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = txId, Amount = 65m, IsPaid = true, FixedExpenseId = feId });
        // Completion detection runs regardless of autoSyncTemplate, so the template is still fetched.
        _fixedExpenses.GetByIdAsync(feId, Arg.Any<CancellationToken>())
            .Returns(new FixedExpense { Id = feId, BudgetProfileId = profileId, Name = "Rent", PlannedAmount = 65m });

        await new TransactionService(Access, _transactions, _profiles, _fixedExpenses, null!, null!, null!, null!, null!, NullLogger<TransactionService>.Instance)
            .MarkTransactionAsPaid(adminId, txId, periodId, new Money(65, 0), new DateOnly(2026, 2, 12), CancellationToken.None);

        await _fixedExpenses.DidNotReceive().UpdateFromPaymentAsync(
            Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MarkAsPaid_TemplateSyncFailure_IsNonFatal_PaymentStillReturned()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        var txId = Guid.NewGuid();
        var feId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = adminId, Name = "B", Cycle = "monthly", AutoUpdatePlannedAmount = true });
        _transactions.MarkTransactionAsPaidAsync(txId, periodId, 65m, new DateOnly(2026, 2, 12), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = txId, Amount = 65m, IsPaid = true, FixedExpenseId = feId });
        _fixedExpenses.GetByIdAsync(feId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<FixedExpense>(new NotFoundException("fixed_expense", feId.ToString())));

        var result = await new TransactionService(Access, _transactions, _profiles, _fixedExpenses, null!, null!, null!, null!, null!, NullLogger<TransactionService>.Instance)
            .MarkTransactionAsPaid(adminId, txId, periodId, new Money(65, 0), new DateOnly(2026, 2, 12), CancellationToken.None);

        Assert.True(result.IsPaid);
    }

    [Fact]
    public async Task UnmarkAsPaid_DismissesConfirmedReview_DropsAliasAndUnexcludes()
    {
        var (adminId, _, periodId) = SetUpOpenPeriod();
        var txId = Guid.NewGuid();
        var feId = Guid.NewGuid();
        var importedTxId = Guid.NewGuid();
        var reviewId = Guid.NewGuid();
        _transactions.UnmarkTransactionAsPaidAsync(txId, periodId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = txId, FixedExpenseId = feId });
        _reviews.ListByMatchedTransactionIdAsync(txId, Arg.Any<CancellationToken>())
            .Returns([new TransactionReview { Id = reviewId, BudgetPeriodId = periodId, TransactionId = importedTxId, MatchedTransactionId = txId, Status = "confirmed" }]);
        _transactions.GetTransactionAsync(importedTxId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = importedTxId, Name = "Netflix.com" });

        await CreateUnmarkHandler().UnmarkTransactionAsPaid(adminId, txId, periodId, CancellationToken.None);

        await _reviews.Received(1).DeleteAliasAsync(feId, "Netflix.com", Arg.Any<CancellationToken>());
        await _transactions.Received(1).SetTransactionExcludedAsync(importedTxId, periodId, false, Arg.Any<CancellationToken>());
        // Dismissed, not reset to pending — the user just undid this match, so it must not
        // immediately resurface as a new suggestion in the Review tab.
        await _reviews.Received(1).DismissConfirmedByMatchedTransactionAsync(txId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnmarkAsPaid_NoConfirmedReviews_SkipsDismiss()
    {
        var (adminId, _, periodId) = SetUpOpenPeriod();
        var txId = Guid.NewGuid();
        _transactions.UnmarkTransactionAsPaidAsync(txId, periodId, Arg.Any<CancellationToken>()).Returns(new Transaction { Id = txId });
        _reviews.ListByMatchedTransactionIdAsync(txId, Arg.Any<CancellationToken>())
            .Returns([new TransactionReview { Id = Guid.NewGuid(), BudgetPeriodId = periodId, TransactionId = Guid.NewGuid(), MatchedTransactionId = txId, Status = "pending" }]);

        await CreateUnmarkHandler().UnmarkTransactionAsPaid(adminId, txId, periodId, CancellationToken.None);

        await _reviews.DidNotReceive().DismissConfirmedByMatchedTransactionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetExcluded_Viewer_ThrowsForbidden()
    {
        var (_, profileId, periodId) = SetUpOpenPeriod();
        var viewerId = Guid.NewGuid();
        _profiles.GetPersonByUserIdAsync(profileId, viewerId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 2, BudgetProfileId = profileId, UserId = viewerId, Role = "viewer" });

        await Assert.ThrowsAsync<ForbiddenException>(() => new TransactionService(Access, _transactions, null!, null!, null!, null!, null!, null!, null!, null!)
            .SetTransactionExcluded(viewerId, Guid.NewGuid(), periodId, true, CancellationToken.None));
    }

    [Fact]
    public async Task SetExcluded_Collaborator_Succeeds()
    {
        var (adminId, _, periodId) = SetUpOpenPeriod();
        var txId = Guid.NewGuid();
        _transactions.SetTransactionExcludedAsync(txId, periodId, true, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = txId, IsExcluded = true });

        var result = await new TransactionService(Access, _transactions, null!, null!, null!, null!, null!, null!, null!, null!)
            .SetTransactionExcluded(adminId, txId, periodId, true, CancellationToken.None);

        Assert.True(result.IsExcluded);
    }

    // ── SetTransactionPeriod (manual override) ─────────────────────────────────

    [Fact]
    public async Task SetPeriod_CollaboratorOnBothPeriods_Succeeds()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        var newPeriodId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        _profiles.GetPeriodByIdAsync(newPeriodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = newPeriodId, BudgetProfileId = profileId, IsArchived = false, StartDate = new DateOnly(2026, 3, 1), EndDate = new DateOnly(2026, 3, 31) });
        _transactions.SetTransactionPeriodOverrideAsync(txId, periodId, newPeriodId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = txId, BudgetPeriodId = newPeriodId, PeriodOverridden = true });

        var result = await new TransactionService(Access, _transactions, null!, null!, null!, null!, null!, null!, null!, null!)
            .SetTransactionPeriod(adminId, txId, periodId, newPeriodId, CancellationToken.None);

        Assert.Equal(newPeriodId, result.BudgetPeriodId);
        Assert.True(result.PeriodOverridden);
        await _transactions.Received(1).SetTransactionPeriodOverrideAsync(txId, periodId, newPeriodId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetPeriod_TransactionNotInTheAuthorizedPeriod_PropagatesNotFound_AndMovesNothing()
    {
        var (adminId, profileId, periodId) = SetUpOpenPeriod();
        var newPeriodId = Guid.NewGuid();
        var foreignTxId = Guid.NewGuid();
        _profiles.GetPeriodByIdAsync(newPeriodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = newPeriodId, BudgetProfileId = profileId, IsArchived = false, StartDate = new DateOnly(2026, 3, 1), EndDate = new DateOnly(2026, 3, 31) });
        // The repository only matches a transaction that is in the period the caller was authorized on.
        _transactions.SetTransactionPeriodOverrideAsync(foreignTxId, periodId, newPeriodId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Transaction>(new NotFoundException("transaction", foreignTxId.ToString())));

        await Assert.ThrowsAsync<NotFoundException>(() => new TransactionService(Access, _transactions, null!, null!, null!, null!, null!, null!, null!, null!)
            .SetTransactionPeriod(adminId, foreignTxId, periodId, newPeriodId, CancellationToken.None));
        await _transactions.Received(1).SetTransactionPeriodOverrideAsync(foreignTxId, periodId, newPeriodId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetPeriod_ViewerOnCurrentPeriod_ThrowsForbidden()
    {
        var (_, profileId, periodId) = SetUpOpenPeriod();
        var viewerId = Guid.NewGuid();
        _profiles.GetPersonByUserIdAsync(profileId, viewerId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 3, BudgetProfileId = profileId, UserId = viewerId, Role = "viewer" });

        await Assert.ThrowsAsync<ForbiddenException>(() => new TransactionService(Access, _transactions, null!, null!, null!, null!, null!, null!, null!, null!)
            .SetTransactionPeriod(viewerId, Guid.NewGuid(), periodId, Guid.NewGuid(), CancellationToken.None));
        await _transactions.DidNotReceive().SetTransactionPeriodOverrideAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetPeriod_NotMemberOfNewPeriodsProfile_ThrowsForbidden()
    {
        var (adminId, _, periodId) = SetUpOpenPeriod();
        var otherProfileId = Guid.NewGuid();
        var newPeriodId = Guid.NewGuid();
        _profiles.GetPeriodByIdAsync(newPeriodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = newPeriodId, BudgetProfileId = otherProfileId, IsArchived = false });
        _profiles.GetByIdAsync(otherProfileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = otherProfileId, UserId = Guid.NewGuid(), Name = "other" });
        _profiles.GetPersonByUserIdAsync(otherProfileId, adminId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPerson>(new NotFoundException("budget_person", adminId.ToString())));

        await Assert.ThrowsAsync<ForbiddenException>(() => new TransactionService(Access, _transactions, null!, null!, null!, null!, null!, null!, null!, null!)
            .SetTransactionPeriod(adminId, Guid.NewGuid(), periodId, newPeriodId, CancellationToken.None));
        await _transactions.DidNotReceive().SetTransactionPeriodOverrideAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetPeriod_NewPeriodDoesNotExist_ThrowsNotFound()
    {
        var (adminId, _, periodId) = SetUpOpenPeriod();
        var missingPeriodId = Guid.NewGuid();
        _profiles.GetPeriodByIdAsync(missingPeriodId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPeriod>(new NotFoundException("budget_period", missingPeriodId.ToString())));

        await Assert.ThrowsAsync<NotFoundException>(() => new TransactionService(Access, _transactions, null!, null!, null!, null!, null!, null!, null!, null!)
            .SetTransactionPeriod(adminId, Guid.NewGuid(), periodId, missingPeriodId, CancellationToken.None));
    }
}
