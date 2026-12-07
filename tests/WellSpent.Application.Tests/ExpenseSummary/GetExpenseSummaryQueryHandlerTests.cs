using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Common;
using WellSpent.Application.ExpenseSummary.GetExpenseSummary;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.ExpenseSummary;

public sealed class GetExpenseSummaryQueryHandlerTests
{
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly IExpenseAllocationRepository _allocations = Substitute.For<IExpenseAllocationRepository>();
    private readonly IFixedExpenseRepository _fixedExpenses = Substitute.For<IFixedExpenseRepository>();
    private BudgetAccessGuard Access => new(_profiles);

    public GetExpenseSummaryQueryHandlerTests()
    {
        _transactions.ListSystemCategoriesAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<string, int>());
        _profiles.ListPeopleAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _allocations.ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _profiles.ListSavingsSourcesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _fixedExpenses.ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _profiles.ListIncomeSourcesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _profiles.ListIncomeEntriesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _transactions.ListPaymentMethodsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _transactions.ListTransactionsAsync(Arg.Any<Guid>(), null, null, null, Arg.Any<CancellationToken>()).Returns([]);
    }

    private GetExpenseSummaryQueryHandler CreateHandler() =>
        new(Access, _profiles, _transactions, _allocations, _fixedExpenses, NullLogger<GetExpenseSummaryQueryHandler>.Instance);

    [Fact]
    public async Task ForbiddenWhenNotMember()
    {
        var profileId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = ownerId, Name = "B" });
        _profiles.GetPersonByUserIdAsync(profileId, callerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPerson>(new NotFoundException("budget_person", callerId.ToString())));

        await Assert.ThrowsAsync<NotFoundException>(() => CreateHandler()
            .Handle(new GetExpenseSummaryQuery(callerId, periodId, false), CancellationToken.None));
    }

    [Fact]
    public async Task ExclusionRules_IsExcludedAndIncomeCategory()
    {
        var profileId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        const int catId = 5, incomeCatId = 6;
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = userId, Name = "B" });
        _transactions.ListSystemCategoriesAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, int> { ["income"] = incomeCatId });
        _transactions.ListTransactionsAsync(periodId, null, null, null, Arg.Any<CancellationToken>()).Returns([
            new Transaction { Id = Guid.NewGuid(), CategoryId = catId, Amount = 40.00m, PlannedAmount = 40.00m, TransactionTypeId = 2, IsExcluded = true },
            new Transaction { Id = Guid.NewGuid(), CategoryId = incomeCatId, Amount = 2000.00m, PlannedAmount = 2000.00m, TransactionTypeId = 2, Flow = TransactionFlow.Income },
            new Transaction { Id = Guid.NewGuid(), CategoryId = catId, Amount = 15.00m, PlannedAmount = 15.00m, TransactionTypeId = 2 },
        ]);

        var resp = await CreateHandler().Handle(new GetExpenseSummaryQuery(userId, periodId, false), CancellationToken.None);

        var cat = Assert.Single(resp.OverviewCategories);
        Assert.Equal(catId, cat.CategoryId);
        Assert.Equal(15.00m, cat.ActualTotal!.Value.ToDecimal());
        Assert.Equal(15.00m, resp.TotalActual.ToDecimal());
    }

    // A credit card payment arrives TWICE from Plaid: positive on the account
    // that paid and negative on the card that was paid, both filed under
    // Payment. Counting both nets the card's own purchases against its own
    // settlement — a real production bug (issue in spend_filter.go).
    [Fact]
    public async Task CardPaymentDoesNotCancelTheCardsOwnPurchases()
    {
        var profileId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        const int personId = 1, shoppingCatId = 20, paymentCatId = 23;
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = userId, Name = "B" });
        _profiles.ListPeopleAsync(profileId, Arg.Any<CancellationToken>())
            .Returns([new BudgetPerson { Id = personId, BudgetProfileId = profileId, Role = "admin" }]);
        _transactions.ListSystemCategoriesAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, int> { ["payment"] = paymentCatId });
        _transactions.ListPaymentMethodsAsync(profileId, Arg.Any<CancellationToken>())
            .Returns([new PaymentMethod { Id = cardId, Name = "Card", BudgetPersonId = personId }]);
        _transactions.ListTransactionsAsync(periodId, null, null, null, Arg.Any<CancellationToken>()).Returns([
            new Transaction { Id = Guid.NewGuid(), CategoryId = shoppingCatId, PaymentMethodId = cardId, Amount = 1477.86m, PlannedAmount = 1477.86m, TransactionTypeId = 2 },
            new Transaction { Id = Guid.NewGuid(), CategoryId = paymentCatId, PaymentMethodId = cardId, Amount = -988.35m, PlannedAmount = -988.35m, TransactionTypeId = 2, Flow = TransactionFlow.Payment },
            new Transaction { Id = Guid.NewGuid(), CategoryId = paymentCatId, PaymentMethodId = cardId, Amount = -518.52m, PlannedAmount = -518.52m, TransactionTypeId = 2, Flow = TransactionFlow.Payment },
        ]);

        var resp = await CreateHandler().Handle(new GetExpenseSummaryQuery(userId, periodId, false), CancellationToken.None);

        Assert.Equal(1477.86m, resp.TotalActual.ToDecimal());
        Assert.Equal(1477.86m, resp.VariableActualTotal.ToDecimal());
        var cat = Assert.Single(resp.OverviewCategories);
        Assert.Equal(shoppingCatId, cat.CategoryId);
        var breakdown = Assert.Single(cat.PersonBreakdowns);
        Assert.Equal(1477.86m, breakdown.ActualTotal.ToDecimal());
    }

    [Fact]
    public async Task FocusedView_ScopesToCallerAndUnattributed()
    {
        var profileId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var spouseUserId = Guid.NewGuid();
        const int catId = 1, myPersonId = 1, spousePersonId = 2;
        var myPmId = Guid.NewGuid();
        var spousePmId = Guid.NewGuid();
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = userId, Name = "B" });
        _profiles.ListPeopleAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new BudgetPerson { Id = myPersonId, BudgetProfileId = profileId, UserId = userId, Role = "admin" },
            new BudgetPerson { Id = spousePersonId, BudgetProfileId = profileId, UserId = spouseUserId, Role = "collaborator" },
        ]);
        _profiles.ListIncomeSourcesAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new IncomeSource { BudgetProfileId = profileId, Name = "Mine", DefaultAmount = 500.00m, BudgetPersonId = myPersonId },
            new IncomeSource { BudgetProfileId = profileId, Name = "Spouse", DefaultAmount = 300.00m, BudgetPersonId = spousePersonId },
            new IncomeSource { BudgetProfileId = profileId, Name = "Unattributed", DefaultAmount = 50.00m },
        ]);
        _profiles.ListIncomeEntriesAsync(periodId, Arg.Any<CancellationToken>()).Returns([
            new IncomeEntry { BudgetPeriodId = periodId, Amount = 500.00m, BudgetPersonId = myPersonId },
            new IncomeEntry { BudgetPeriodId = periodId, Amount = 300.00m, BudgetPersonId = spousePersonId },
            new IncomeEntry { BudgetPeriodId = periodId, Amount = 50.00m },
        ]);
        _transactions.ListPaymentMethodsAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new PaymentMethod { Id = myPmId, Name = "Mine", BudgetPersonId = myPersonId },
            new PaymentMethod { Id = spousePmId, Name = "Spouse", BudgetPersonId = spousePersonId },
        ]);
        _transactions.ListTransactionsAsync(periodId, null, null, null, Arg.Any<CancellationToken>()).Returns([
            new Transaction { Id = Guid.NewGuid(), CategoryId = catId, PaymentMethodId = myPmId, Amount = 60.00m, PlannedAmount = 60.00m, TransactionTypeId = 2 },
            new Transaction { Id = Guid.NewGuid(), CategoryId = catId, PaymentMethodId = spousePmId, Amount = 40.00m, PlannedAmount = 40.00m, TransactionTypeId = 2 },
            new Transaction { Id = Guid.NewGuid(), CategoryId = catId, Amount = 10.00m, PlannedAmount = 10.00m, TransactionTypeId = 2 },
        ]);

        var resp = await CreateHandler().Handle(new GetExpenseSummaryQuery(userId, periodId, true), CancellationToken.None);

        Assert.Equal(550.00m, resp.IncomeFromSources.ToDecimal());
        Assert.Equal(550.00m, resp.IncomeFromEntries.ToDecimal());
        Assert.Equal(70.00m, resp.TotalActual.ToDecimal());
        Assert.Equal(70.00m, Assert.Single(resp.OverviewCategories).ActualTotal!.Value.ToDecimal());
        // Only the caller's own card under focused view; the spouse's spending isn't there to show.
        var mine = Assert.Single(resp.People);
        Assert.Equal(myPersonId, mine.BudgetPersonId);
        Assert.Equal(60.00m, mine.SpentActual.ToDecimal());
        Assert.Equal(10.00m, resp.UnattributedSpent.ToDecimal());
    }

    [Fact]
    public async Task FullView_IncludesEveryone()
    {
        var profileId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var spouseUserId = Guid.NewGuid();
        const int catId = 1, myPersonId = 1, spousePersonId = 2;
        var myPmId = Guid.NewGuid();
        var spousePmId = Guid.NewGuid();
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = userId, Name = "B" });
        _profiles.ListPeopleAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new BudgetPerson { Id = myPersonId, BudgetProfileId = profileId, UserId = userId, Role = "admin" },
            new BudgetPerson { Id = spousePersonId, BudgetProfileId = profileId, UserId = spouseUserId, Role = "collaborator" },
        ]);
        _transactions.ListPaymentMethodsAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new PaymentMethod { Id = myPmId, Name = "Mine", BudgetPersonId = myPersonId },
            new PaymentMethod { Id = spousePmId, Name = "Spouse", BudgetPersonId = spousePersonId },
        ]);
        _transactions.ListTransactionsAsync(periodId, null, null, null, Arg.Any<CancellationToken>()).Returns([
            new Transaction { Id = Guid.NewGuid(), CategoryId = catId, PaymentMethodId = myPmId, Amount = 60.00m, PlannedAmount = 60.00m, TransactionTypeId = 2 },
            new Transaction { Id = Guid.NewGuid(), CategoryId = catId, PaymentMethodId = spousePmId, Amount = 40.00m, PlannedAmount = 40.00m, TransactionTypeId = 2 },
        ]);

        var resp = await CreateHandler().Handle(new GetExpenseSummaryQuery(userId, periodId, false), CancellationToken.None);

        Assert.Equal(100.00m, resp.TotalActual.ToDecimal());
    }

    [Fact]
    public async Task ActualIncome_PopulatedFromNonExcludedIncomeCategoryTransactions()
    {
        var profileId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        const int incomeCatId = 6;
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = userId, Name = "B" });
        _transactions.ListSystemCategoriesAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, int> { ["income"] = incomeCatId });
        _transactions.ListTransactionsAsync(periodId, null, null, null, Arg.Any<CancellationToken>()).Returns([
            new Transaction { Id = Guid.NewGuid(), CategoryId = incomeCatId, Amount = -2000.00m, PlannedAmount = -2000.00m, TransactionTypeId = 2, Flow = TransactionFlow.Income },
            // Excluded payroll deposit — must not count toward actual income.
            new Transaction { Id = Guid.NewGuid(), CategoryId = incomeCatId, Amount = -300.00m, PlannedAmount = -300.00m, TransactionTypeId = 2, Flow = TransactionFlow.Income, IsExcluded = true },
        ]);

        var resp = await CreateHandler().Handle(new GetExpenseSummaryQuery(userId, periodId, false), CancellationToken.None);

        Assert.Equal(2000.00m, resp.ActualIncomeTotal.ToDecimal());
    }

    [Fact]
    public async Task FocusedView_RestrictsActualIncomeToCallerAndUnattributed()
    {
        var profileId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var spouseUserId = Guid.NewGuid();
        const int incomeCatId = 6, myPersonId = 1, spousePersonId = 2;
        var myPmId = Guid.NewGuid();
        var spousePmId = Guid.NewGuid();
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = userId, Name = "B" });
        _profiles.ListPeopleAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new BudgetPerson { Id = myPersonId, BudgetProfileId = profileId, UserId = userId, Role = "admin" },
            new BudgetPerson { Id = spousePersonId, BudgetProfileId = profileId, UserId = spouseUserId, Role = "collaborator" },
        ]);
        _transactions.ListSystemCategoriesAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, int> { ["income"] = incomeCatId });
        _transactions.ListPaymentMethodsAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new PaymentMethod { Id = myPmId, Name = "Mine", BudgetPersonId = myPersonId },
            new PaymentMethod { Id = spousePmId, Name = "Spouse", BudgetPersonId = spousePersonId },
        ]);
        _transactions.ListTransactionsAsync(periodId, null, null, null, Arg.Any<CancellationToken>()).Returns([
            new Transaction { Id = Guid.NewGuid(), CategoryId = incomeCatId, PaymentMethodId = myPmId, Amount = -1000.00m, PlannedAmount = -1000.00m, TransactionTypeId = 2, Flow = TransactionFlow.Income },
            new Transaction { Id = Guid.NewGuid(), CategoryId = incomeCatId, PaymentMethodId = spousePmId, Amount = -800.00m, PlannedAmount = -800.00m, TransactionTypeId = 2, Flow = TransactionFlow.Income },
            new Transaction { Id = Guid.NewGuid(), CategoryId = incomeCatId, Amount = -20.00m, PlannedAmount = -20.00m, TransactionTypeId = 2, Flow = TransactionFlow.Income },
        ]);

        var resp = await CreateHandler().Handle(new GetExpenseSummaryQuery(userId, periodId, true), CancellationToken.None);

        // Spouse's income is scoped out; mine + unattributed remain.
        Assert.Equal(1020.00m, resp.ActualIncomeTotal.ToDecimal());
        var breakdown = Assert.Single(resp.ActualIncomeByPerson);
        Assert.Equal(myPersonId, breakdown.BudgetPersonId);
        Assert.Equal(1000.00m, breakdown.ActualIncome.ToDecimal());
    }

    [Fact]
    public async Task SupersededIncomeSource_ExcludedFromIncomeFromSources()
    {
        var profileId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = userId, Name = "B" });
        _profiles.ListIncomeSourcesAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new IncomeSource { Id = 1, BudgetProfileId = profileId, Name = "Old schedule", DefaultAmount = 500.00m, EffectiveTo = new DateOnly(2026, 2, 1) },
            new IncomeSource { Id = 2, BudgetProfileId = profileId, Name = "Current schedule", DefaultAmount = 600.00m, EffectiveFrom = new DateOnly(2026, 2, 1) },
        ]);

        var resp = await CreateHandler().Handle(new GetExpenseSummaryQuery(userId, periodId, false), CancellationToken.None);

        // Only the current (EffectiveTo == null) row counts — the superseded one must not double it up.
        Assert.Equal(600.00m, resp.IncomeFromSources.ToDecimal());
    }

    // ── brought in from earlier periods (#143) ───────────────────────────────────────────────

    private static readonly DateOnly Jan = new(2026, 1, 1);

    /// <summary>A budget with one person who plans 1000 of income a period; each earlier period spends and receives the given amounts, oldest first.</summary>
    private (GetExpenseSummaryQueryHandler Handler, List<Guid> PeriodIds, Guid UserId) BudgetWith(params (decimal Spent, decimal Received)[] earlier)
    {
        var profileId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var method = new PaymentMethod { Id = Guid.NewGuid(), Name = "Card", BudgetPersonId = 1 };
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = userId, Name = "B" });
        _profiles.ListPeopleAsync(profileId, Arg.Any<CancellationToken>()).Returns([new BudgetPerson { Id = 1, UserId = userId, UserName = "Me", Role = "admin" }]);
        _profiles.ListIncomeSourcesAsync(profileId, Arg.Any<CancellationToken>())
            .Returns([new IncomeSource { Name = "Pay", BudgetPersonId = 1, DefaultAmount = 1000m, EffectiveTo = null }]);
        _transactions.ListPaymentMethodsAsync(profileId, Arg.Any<CancellationToken>()).Returns([method]);

        var periods = new List<BudgetPeriod>();
        for (var i = 0; i <= earlier.Length; i++)
        {
            var period = new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = profileId, StartDate = Jan.AddMonths(i), EndDate = Jan.AddMonths(i + 1).AddDays(-1) };
            periods.Add(period);
            var (spend, received) = i < earlier.Length ? earlier[i] : (0m, 0m);
            var rows = new List<Transaction>();
            if (spend != 0m) rows.Add(new Transaction { Id = Guid.NewGuid(), BudgetPeriodId = period.Id, PaymentMethodId = method.Id, CategoryId = 5, Amount = spend, PlannedAmount = spend, TransactionTypeId = 2, Flow = TransactionFlow.Spend });
            if (received != 0m) rows.Add(new Transaction { Id = Guid.NewGuid(), BudgetPeriodId = period.Id, PaymentMethodId = method.Id, Amount = -received, PlannedAmount = -received, TransactionTypeId = 2, Flow = TransactionFlow.Income });
            _transactions.ListTransactionsAsync(period.Id, null, null, null, Arg.Any<CancellationToken>()).Returns(rows);
            _profiles.GetPeriodByIdAsync(period.Id, Arg.Any<CancellationToken>()).Returns(period);
        }
        // The repository lists newest first.
        _profiles.ListPeriodsAsync(profileId, Arg.Any<CancellationToken>()).Returns(Enumerable.Reverse(periods).ToList());
        return (CreateHandler(), periods.Select(p => p.Id).ToList(), userId);
    }

    [Fact]
    public async Task BroughtIn_IsOmitted_UnlessAskedFor()
    {
        var (handler, periodIds, userId) = BudgetWith((300m, 1000m), (1500m, 1000m));
        var currentId = periodIds[^1];

        var summary = await handler.Handle(new GetExpenseSummaryQuery(userId, currentId, false), CancellationToken.None);

        Assert.Null(Assert.Single(summary.People).BroughtIn);
        await _profiles.DidNotReceive().ListPeriodsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BroughtIn_SumsTheLeftOfEveryEarlierPeriod_SignedAcrossMonths()
    {
        // Left per earlier month: 1000 received - 300 = +700, then 1000 - 1500 = -500, so +200 comes in.
        var (handler, periodIds, userId) = BudgetWith((300m, 1000m), (1500m, 1000m));
        var currentId = periodIds[^1];

        var summary = await handler.Handle(new GetExpenseSummaryQuery(userId, currentId, false, IncludeBroughtIn: true), CancellationToken.None);

        Assert.Equal(200m, Assert.Single(summary.People).BroughtIn!.Value.ToDecimal());
    }

    [Fact]
    public async Task BroughtIn_IsAbsent_OnTheFirstPeriod_BecauseNothingIsEarlier()
    {
        var (handler, periodIds, userId) = BudgetWith((300m, 1000m), (1500m, 1000m));

        var summary = await handler.Handle(new GetExpenseSummaryQuery(userId, periodIds[0], false, IncludeBroughtIn: true), CancellationToken.None);

        Assert.Null(Assert.Single(summary.People).BroughtIn);
    }

    [Fact]
    public async Task BroughtIn_OnAMiddlePeriod_OnlyCountsWhatCameBefore()
    {
        var (handler, periodIds, userId) = BudgetWith((300m, 1000m), (1500m, 1000m));

        var summary = await handler.Handle(new GetExpenseSummaryQuery(userId, periodIds[1], false, IncludeBroughtIn: true), CancellationToken.None);

        Assert.Equal(700m, Assert.Single(summary.People).BroughtIn!.Value.ToDecimal());
    }

    [Fact]
    public async Task BroughtIn_CountsIncomeActuallyReceived_NotThePlannedIncome()
    {
        // Planned income is 1000, but only 400 arrived in the first period and nothing in the second.
        var (handler, periodIds, userId) = BudgetWith((55m, 400m), (55m, 0m));

        var summary = await handler.Handle(new GetExpenseSummaryQuery(userId, periodIds[^1], false, IncludeBroughtIn: true), CancellationToken.None);

        Assert.Equal(345m + -55m, Assert.Single(summary.People).BroughtIn!.Value.ToDecimal()); // 400-55 then 0-55: +290, not +1890
    }

    [Fact]
    public async Task BroughtIn_FocusedView_StillCountsTheCallersOwnPerson()
    {
        var (handler, periodIds, userId) = BudgetWith((300m, 1000m), (1500m, 1000m));
        var currentId = periodIds[^1];

        var summary = await handler.Handle(new GetExpenseSummaryQuery(userId, currentId, true, IncludeBroughtIn: true), CancellationToken.None);

        Assert.Equal(200m, Assert.Single(summary.People).BroughtIn!.Value.ToDecimal());
    }
}
