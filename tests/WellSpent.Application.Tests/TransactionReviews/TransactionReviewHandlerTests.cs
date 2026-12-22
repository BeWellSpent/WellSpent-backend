using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Common;
using WellSpent.Application.Configuration;
using WellSpent.Application.Notifications;
using WellSpent.Application.TransactionReviews;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.TransactionReviews;

public sealed class TransactionReviewHandlerTests
{
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly IFixedExpenseRepository _fixedExpenses = Substitute.For<IFixedExpenseRepository>();
    private readonly ITransactionReviewRepository _reviews = Substitute.For<ITransactionReviewRepository>();
    private BudgetAccessGuard Access => new(_profiles);

    private NotificationDispatcher Notifications => new(
        Substitute.For<INotificationRepository>(), _profiles, Substitute.For<IUserRepository>(), Substitute.For<IPushSender>(), _transactions,
        Substitute.For<IExpenseAllocationRepository>(), Substitute.For<IEmailSender>(),
        Options.Create(new AuthOptions()), NullLogger<NotificationDispatcher>.Instance);

    private (Guid AdminId, Guid ProfileId) SetUpProfile()
    {
        var profileId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = adminId, Name = "B" });
        return (adminId, profileId);
    }

    // ── ListTransactionReviews ────────────────────────────────────────────

    [Fact]
    public async Task List_NonMember_ThrowsForbidden_NeverNotFound()
    {
        var (_, profileId) = SetUpProfile();
        var strangerId = Guid.NewGuid();
        _profiles.GetPersonByUserIdAsync(profileId, strangerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPerson>(new NotFoundException("budget_person", strangerId.ToString())));

        await Assert.ThrowsAsync<ForbiddenException>(() => new TransactionReviewService(Access, _reviews, null!, null!, null!, null!, null!)
            .ListTransactionReviews(strangerId, profileId, CancellationToken.None));
    }

    [Fact]
    public async Task List_Member_Succeeds()
    {
        var (adminId, profileId) = SetUpProfile();
        _reviews.ListAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new TransactionReviewListRow(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 80m, "pending", DateTime.UtcNow, "Netflix", 15.49m, "Netflix (fixed)", 1, 1),
        ]);

        var result = await new TransactionReviewService(Access, _reviews, null!, null!, null!, null!, null!)
            .ListTransactionReviews(adminId, profileId, CancellationToken.None);

        Assert.Single(result);
        Assert.Equal(80, result[0].MatchScore);
    }

    [Fact]
    public async Task List_CarriesWhereTheTransactionCameFrom()
    {
        var (adminId, profileId) = SetUpProfile();
        _reviews.ListAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new TransactionReviewListRow(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 92m, "pending", DateTime.UtcNow,
                "NETFLIX.COM", 17.99m, "Netflix", 1, 1, new DateOnly(2026, 11, 9), "Chase Sapphire", true, 15.49m),
        ]);

        var review = (await new TransactionReviewService(Access, _reviews, null!, null!, null!, null!, null!)
            .ListTransactionReviews(adminId, profileId, CancellationToken.None)).Single();

        Assert.Equal(new DateOnly(2026, 11, 9), review.TransactionDate);
        Assert.Equal("Chase Sapphire", review.TransactionPaymentMethodName);
        Assert.True(review.TransactionImported);
        Assert.Equal(15, review.MatchedTransactionPlannedAmount.Units);
    }

    // ── MarkTransactionForReview ──────────────────────────────────────────

    [Fact]
    public async Task MarkForReview_Success()
    {
        var (adminId, profileId) = SetUpProfile();
        var periodId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var matchedId = Guid.NewGuid();
        _transactions.GetTransactionAsync(txId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = txId, TransactionTypeId = 2, BudgetPeriodId = periodId });
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _transactions.GetTransactionAsync(matchedId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = matchedId, TransactionTypeId = 1, BudgetPeriodId = periodId });
        _reviews.UpsertAsync(periodId, txId, matchedId, 100.0m, Arg.Any<CancellationToken>())
            .Returns(new TransactionReview { Id = Guid.NewGuid(), BudgetPeriodId = periodId, TransactionId = txId, MatchedTransactionId = matchedId, MatchScore = 100.0m, Status = "pending" });

        var result = await new TransactionReviewService(Access, _reviews, _transactions, null!, _profiles, null!, Notifications)
            .MarkTransactionForReview(adminId, txId, matchedId, profileId, CancellationToken.None);

        Assert.Equal(100, result.MatchScore);
        Assert.Equal("pending", result.Status);
    }

    [Fact]
    public async Task MarkForReview_Forbidden_WhenViewer()
    {
        var (_, profileId) = SetUpProfile();
        var viewerId = Guid.NewGuid();
        _profiles.GetPersonByUserIdAsync(profileId, viewerId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 1, BudgetProfileId = profileId, UserId = viewerId, Role = "viewer" });

        await Assert.ThrowsAsync<ForbiddenException>(() => new TransactionReviewService(Access, _reviews, _transactions, null!, _profiles, null!, Notifications)
            .MarkTransactionForReview(viewerId, Guid.NewGuid(), Guid.NewGuid(), profileId, CancellationToken.None));
    }

    [Fact]
    public async Task MarkForReview_Invalid_WhenFixed()
    {
        var (adminId, profileId) = SetUpProfile();
        var txId = Guid.NewGuid();
        _transactions.GetTransactionAsync(txId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = txId, TransactionTypeId = 1, BudgetPeriodId = Guid.NewGuid() });

        await Assert.ThrowsAsync<AppValidationException>(() => new TransactionReviewService(Access, _reviews, _transactions, null!, _profiles, null!, Notifications)
            .MarkTransactionForReview(adminId, txId, Guid.NewGuid(), profileId, CancellationToken.None));
    }

    [Fact]
    public async Task MarkForReview_Forbidden_WhenMatchedTransactionOtherPeriod()
    {
        var (adminId, profileId) = SetUpProfile();
        var periodId = Guid.NewGuid();
        var otherPeriodId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var matchedId = Guid.NewGuid();
        _transactions.GetTransactionAsync(txId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = txId, TransactionTypeId = 2, BudgetPeriodId = periodId });
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _transactions.GetTransactionAsync(matchedId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = matchedId, TransactionTypeId = 1, BudgetPeriodId = otherPeriodId });

        await Assert.ThrowsAsync<ForbiddenException>(() => new TransactionReviewService(Access, _reviews, _transactions, null!, _profiles, null!, Notifications)
            .MarkTransactionForReview(adminId, txId, matchedId, profileId, CancellationToken.None));
    }

    // ── ConfirmTransactionReview ──────────────────────────────────────────

    [Fact]
    public async Task Confirm_FixedExpenseMatch_MarksPaidAndSavesAlias()
    {
        var (adminId, profileId) = SetUpProfile();
        var periodId = Guid.NewGuid();
        var reviewId = Guid.NewGuid();
        var importedTxId = Guid.NewGuid();
        var matchedTxId = Guid.NewGuid();
        var feId = Guid.NewGuid();

        _reviews.GetByIdAsync(reviewId, Arg.Any<CancellationToken>())
            .Returns(new TransactionReview { Id = reviewId, BudgetPeriodId = periodId, TransactionId = importedTxId, MatchedTransactionId = matchedTxId, Status = "pending" });
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _transactions.GetTransactionAsync(matchedTxId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = matchedTxId, IsPaid = false, BudgetPeriodId = periodId, FixedExpenseId = feId });
        _transactions.GetTransactionAsync(importedTxId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = importedTxId, Name = "NETFLIX.COM", Amount = 800.00m });
        _reviews.ListByMatchedTransactionIdAsync(matchedTxId, Arg.Any<CancellationToken>()).Returns([]);
        _transactions.MarkTransactionAsPaidAsync(matchedTxId, periodId, 800.00m, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = matchedTxId, FixedExpenseId = feId, IsPaid = true });
        _fixedExpenses.GetByIdAsync(feId, Arg.Any<CancellationToken>())
            .Returns(new FixedExpense { Id = feId, BudgetProfileId = profileId, Name = "Netflix", PlannedAmount = 15.49m });
        _transactions.SetTransactionExcludedAsync(importedTxId, periodId, true, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = importedTxId, IsExcluded = true });

        await new TransactionReviewService(Access, _reviews, _transactions, _fixedExpenses, _profiles, NullLogger<TransactionReviewService>.Instance, null!)
            .ConfirmTransactionReview(adminId, reviewId, CancellationToken.None);

        await _transactions.Received(1).MarkTransactionAsPaidAsync(matchedTxId, periodId, 800.00m, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
        await _reviews.Received(1).CreateAliasAsync(feId, "NETFLIX.COM", Arg.Any<CancellationToken>());
        await _transactions.Received(1).SetTransactionExcludedAsync(importedTxId, periodId, true, Arg.Any<CancellationToken>());
        await _reviews.Received(1).UpdateStatusAsync(reviewId, "confirmed", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Confirm_AlreadyPaid_SkipsMarkAsPaid()
    {
        var (adminId, profileId) = SetUpProfile();
        var periodId = Guid.NewGuid();
        var reviewId = Guid.NewGuid();
        var matchedTxId = Guid.NewGuid();
        var importedTxId = Guid.NewGuid();

        _reviews.GetByIdAsync(reviewId, Arg.Any<CancellationToken>())
            .Returns(new TransactionReview { Id = reviewId, BudgetPeriodId = periodId, TransactionId = importedTxId, MatchedTransactionId = matchedTxId, Status = "pending" });
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _transactions.GetTransactionAsync(matchedTxId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = matchedTxId, IsPaid = true, BudgetPeriodId = periodId });
        _transactions.GetTransactionAsync(importedTxId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = importedTxId });
        _reviews.ListByMatchedTransactionIdAsync(matchedTxId, Arg.Any<CancellationToken>()).Returns([]);
        _transactions.SetTransactionExcludedAsync(importedTxId, periodId, true, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = importedTxId, IsExcluded = true });

        await new TransactionReviewService(Access, _reviews, _transactions, _fixedExpenses, _profiles, NullLogger<TransactionReviewService>.Instance, null!)
            .ConfirmTransactionReview(adminId, reviewId, CancellationToken.None);

        await _transactions.DidNotReceive().MarkTransactionAsPaidAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<decimal>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    // A split match's second confirm must sum in the first's amount too.
    [Fact]
    public async Task Confirm_SumsAlreadyConfirmedSiblings()
    {
        var (adminId, profileId) = SetUpProfile();
        var periodId = Guid.NewGuid();
        var reviewId = Guid.NewGuid();
        var matchedTxId = Guid.NewGuid();
        var thisTxId = Guid.NewGuid();
        var siblingReviewId = Guid.NewGuid();
        var siblingTxId = Guid.NewGuid();

        _reviews.GetByIdAsync(reviewId, Arg.Any<CancellationToken>())
            .Returns(new TransactionReview { Id = reviewId, BudgetPeriodId = periodId, TransactionId = thisTxId, MatchedTransactionId = matchedTxId, Status = "pending" });
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _transactions.GetTransactionAsync(matchedTxId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = matchedTxId, IsPaid = true, BudgetPeriodId = periodId });
        _transactions.GetTransactionAsync(thisTxId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = thisTxId, Amount = 300.00m });
        _transactions.GetTransactionAsync(siblingTxId, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = siblingTxId, Amount = 200.00m });
        _reviews.ListByMatchedTransactionIdAsync(matchedTxId, Arg.Any<CancellationToken>()).Returns([
            new TransactionReview { Id = reviewId, BudgetPeriodId = periodId, TransactionId = thisTxId, MatchedTransactionId = matchedTxId, Status = "pending" },
            new TransactionReview { Id = siblingReviewId, BudgetPeriodId = periodId, TransactionId = siblingTxId, MatchedTransactionId = matchedTxId, Status = "confirmed" },
        ]);
        _transactions.MarkTransactionAsPaidAsync(matchedTxId, periodId, 500.00m, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = matchedTxId, IsPaid = true });
        _transactions.SetTransactionExcludedAsync(thisTxId, periodId, true, Arg.Any<CancellationToken>())
            .Returns(new Transaction { Id = thisTxId, IsExcluded = true });

        await new TransactionReviewService(Access, _reviews, _transactions, _fixedExpenses, _profiles, NullLogger<TransactionReviewService>.Instance, null!)
            .ConfirmTransactionReview(adminId, reviewId, CancellationToken.None);

        await _transactions.Received(1).MarkTransactionAsPaidAsync(matchedTxId, periodId, 500.00m, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    private Guid SetUpViewerReview(Guid profileId, out Guid reviewId)
    {
        var periodId = Guid.NewGuid();
        reviewId = Guid.NewGuid();
        var viewerId = Guid.NewGuid();
        _reviews.GetByIdAsync(reviewId, Arg.Any<CancellationToken>())
            .Returns(new TransactionReview { Id = reviewId, BudgetPeriodId = periodId, TransactionId = Guid.NewGuid(), Status = "pending" });
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>()).Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _profiles.GetPersonByUserIdAsync(profileId, viewerId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 3, BudgetProfileId = profileId, UserId = viewerId, Role = "viewer" });
        return viewerId;
    }

    [Fact]
    public async Task Confirm_Viewer_IsForbidden_AndChangesNothing()
    {
        var (_, profileId) = SetUpProfile();
        var viewerId = SetUpViewerReview(profileId, out var reviewId);

        await Assert.ThrowsAsync<ForbiddenException>(() => new TransactionReviewService(Access, _reviews, _transactions, _fixedExpenses, _profiles, NullLogger<TransactionReviewService>.Instance, null!)
            .ConfirmTransactionReview(viewerId, reviewId, CancellationToken.None));

        await _reviews.DidNotReceiveWithAnyArgs().UpdateStatusAsync(default, default!, default);
        await _transactions.DidNotReceiveWithAnyArgs().DeleteTransactionAsync(default, default, default);
    }

    [Fact]
    public async Task Dismiss_Viewer_IsForbidden_AndChangesNothing()
    {
        var (_, profileId) = SetUpProfile();
        var viewerId = SetUpViewerReview(profileId, out var reviewId);

        await Assert.ThrowsAsync<ForbiddenException>(() => new TransactionReviewService(Access, _reviews, _transactions, _fixedExpenses, _profiles, NullLogger<TransactionReviewService>.Instance, null!)
            .DismissTransactionReview(viewerId, reviewId, CancellationToken.None));

        await _reviews.DidNotReceiveWithAnyArgs().UpdateStatusAsync(default, default!, default);
    }

    // ── DismissTransactionReview ──────────────────────────────────────────

    [Fact]
    public async Task Dismiss_Success()
    {
        var (adminId, profileId) = SetUpProfile();
        var periodId = Guid.NewGuid();
        var reviewId = Guid.NewGuid();
        _reviews.GetByIdAsync(reviewId, Arg.Any<CancellationToken>())
            .Returns(new TransactionReview { Id = reviewId, BudgetPeriodId = periodId, Status = "pending" });
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });

        await new TransactionReviewService(Access, _reviews, null!, null!, null!, null!, null!)
            .DismissTransactionReview(adminId, reviewId, CancellationToken.None);

        await _reviews.Received(1).UpdateStatusAsync(reviewId, "dismissed", Arg.Any<CancellationToken>());
    }
}
