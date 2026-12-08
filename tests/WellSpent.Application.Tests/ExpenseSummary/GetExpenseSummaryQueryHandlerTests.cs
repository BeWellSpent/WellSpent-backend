using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Common;
using WellSpent.Application.ExpenseSummary;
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

    private ExpenseSummaryService CreateHandler() =>
        new(Access, _profiles, _transactions, _allocations, _fixedExpenses, NullLogger<ExpenseSummaryService>.Instance);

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
            .GetExpenseSummary(callerId, periodId, false, ct: CancellationToken.None));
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

        var resp = await CreateHandler().GetExpenseSummary(userId, periodId, false, ct: CancellationToken.None);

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

        var resp = await CreateHandler().GetExpenseSummary(userId, periodId, false, ct: CancellationToken.None);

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

        var resp = await CreateHandler().GetExpenseSummary(userId, periodId, true, ct: CancellationToken.None);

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

        var resp = await CreateHandler().GetExpenseSummary(userId, periodId, false, ct: CancellationToken.None);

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

        var resp = await CreateHandler().GetExpenseSummary(userId, periodId, false, ct: CancellationToken.None);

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

        var resp = await CreateHandler().GetExpenseSummary(userId, periodId, true, ct: CancellationToken.None);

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

        var resp = await CreateHandler().GetExpenseSummary(userId, periodId, false, ct: CancellationToken.None);

        // Only the current (EffectiveTo == null) row counts — the superseded one must not double it up.
        Assert.Equal(600.00m, resp.IncomeFromSources.ToDecimal());
    }

    // ── real cash: balances, card payments, left after bills (#146) ──────────────────────────

    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    /// <summary>
    /// One person paid 3000 a period. Last period (ended) charged 800 on the card; this period (in progress) the
    /// paycheck landed, 1000 went from checking to the card and 700 more was charged. The bank now reports checking
    /// 2000 and the card <paramref name="cardOwedNow"/>.
    /// </summary>
    private (ExpenseSummaryService Handler, Guid Last, Guid Current, Guid UserId) CashBudget(decimal cardOwedNow = 500m, bool withChecking = true)
    {
        var profileId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var asOf = DateTimeOffset.UtcNow;
        var checking = new PaymentMethod { Id = Guid.NewGuid(), Name = "Checking", BudgetPersonId = 1, PaymentTypeId = 3, BalanceOwed = 2000m, BalanceAsOf = asOf, BalanceSource = "plaid" };
        var card = new PaymentMethod { Id = Guid.NewGuid(), Name = "Card", BudgetPersonId = 1, PaymentTypeId = 2, BalanceOwed = cardOwedNow, BalanceAsOf = asOf, BalanceSource = "plaid" };
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = userId, Name = "B" });
        _profiles.ListPeopleAsync(profileId, Arg.Any<CancellationToken>()).Returns([new BudgetPerson { Id = 1, UserId = userId, UserName = "Me", Role = "admin" }]);
        _profiles.ListIncomeSourcesAsync(profileId, Arg.Any<CancellationToken>())
            .Returns([new IncomeSource { Name = "Pay", BudgetPersonId = 1, DefaultAmount = 3000m, EffectiveTo = null }]);
        _transactions.ListPaymentMethodsAsync(profileId, Arg.Any<CancellationToken>()).Returns(withChecking ? [checking, card] : [card]);

        var last = new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = profileId, StartDate = Today.AddDays(-60), EndDate = Today.AddDays(-31) };
        var current = new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = profileId, StartDate = Today.AddDays(-30), EndDate = Today.AddDays(5) };
        Transaction Row(BudgetPeriod period, PaymentMethod pm, decimal amount, string flow, int day) => new()
        {
            Id = Guid.NewGuid(), BudgetPeriodId = period.Id, PaymentMethodId = pm.Id, CategoryId = flow == TransactionFlow.Spend ? 5 : null, Amount = amount, PlannedAmount = amount,
            TransactionTypeId = 2, Flow = flow, Date = period.StartDate.AddDays(day), PlaidTransactionId = Guid.NewGuid().ToString(),
        };
        var lastRows = new List<Transaction> { Row(last, card, 800m, TransactionFlow.Spend, 3) };
        var currentRows = new List<Transaction>
        {
            Row(current, checking, -3000m, TransactionFlow.Income, 1),
            Row(current, checking, 1000m, TransactionFlow.Payment, 2),
            Row(current, card, -1000m, TransactionFlow.Payment, 2),
            Row(current, card, 700m, TransactionFlow.Spend, 3),
        };
        _transactions.ListTransactionsAsync(last.Id, null, null, null, Arg.Any<CancellationToken>()).Returns(lastRows);
        _transactions.ListTransactionsAsync(current.Id, null, null, null, Arg.Any<CancellationToken>()).Returns(currentRows);
        _transactions.ListBalanceRowsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns([.. lastRows, .. currentRows]);
        _profiles.GetPeriodByIdAsync(last.Id, Arg.Any<CancellationToken>()).Returns(last);
        _profiles.GetPeriodByIdAsync(current.Id, Arg.Any<CancellationToken>()).Returns(current);
        _profiles.ListPeriodsAsync(profileId, Arg.Any<CancellationToken>()).Returns([current, last]);
        return (CreateHandler(), last.Id, current.Id, userId);
    }

    [Fact]
    public async Task Cash_IsOmitted_UnlessAskedFor()
    {
        var (handler, _, current, userId) = CashBudget();

        var me = Assert.Single((await handler.GetExpenseSummary(userId, current, false, ct: CancellationToken.None)).People);

        Assert.Null(me.CheckingBalance);
        Assert.Null(me.SpentWithCardDebt);
        await _transactions.DidNotReceive().ListBalanceRowsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cash_InProgress_LeftIsCheckingPlusIncomeStillDueMinusBillsAndCards()
    {
        var (handler, _, current, userId) = CashBudget();

        var me = Assert.Single((await handler.GetExpenseSummary(userId, current, false, includeCash: true, CancellationToken.None)).People);

        Assert.Equal(2000m, me.CheckingBalance!.Value.ToDecimal());
        Assert.Equal(2000m, me.CheckingChange!.Value.ToDecimal());   // 0 before payday: +3000 paid, -1000 to the card
        Assert.Equal(500m, me.CardsOwed!.Value.ToDecimal());
        Assert.Equal(800m, me.PaidToEarlierMonths!.Value.ToDecimal()); // 800 owed at the start; the other 200 paid this period's charges
        Assert.Null(me.PaidBeforeTracking);
        Assert.Equal(me.SpentActual.ToDecimal() + 800m, me.SpentWithCardDebt!.Value.ToDecimal()); // only the old debt is added; the other 200 is already in spent
        Assert.Equal(2000m - 500m, me.LeftAfterBills.ToDecimal());   // all income arrived, nothing still to pay
    }

    [Fact]
    public async Task Cash_EndedPeriod_LeftIsCheckingMinusOwedAtItsEnd()
    {
        var (handler, last, _, userId) = CashBudget();

        var me = Assert.Single((await handler.GetExpenseSummary(userId, last, false, includeCash: true, CancellationToken.None)).People);

        Assert.Equal(0m, me.CheckingBalance!.Value.ToDecimal());
        Assert.Equal(800m, me.CardsOwed!.Value.ToDecimal());
        Assert.Equal(-800m, me.LeftAfterBills.ToDecimal());
    }

    [Fact]
    public async Task Cash_DebtFromBeforeTheBudget_IsPaidFirstAndReportedApart()
    {
        // The card now owes 800, so 300 was already on it before the first period.
        var (handler, _, current, userId) = CashBudget(cardOwedNow: 800m);

        var me = Assert.Single((await handler.GetExpenseSummary(userId, current, false, includeCash: true, CancellationToken.None)).People);

        Assert.Equal(300m, me.PaidBeforeTracking!.Value.ToDecimal());
        Assert.Equal(700m, me.PaidToEarlierMonths!.Value.ToDecimal());
        Assert.Equal(me.SpentActual.ToDecimal() + 700m + 300m, me.SpentWithCardDebt!.Value.ToDecimal());
    }

    [Fact]
    public async Task Cash_WithoutAChecking_BalanceKeepsTheBudgetRule()
    {
        var (handler, _, current, userId) = CashBudget(withChecking: false);

        var me = Assert.Single((await handler.GetExpenseSummary(userId, current, false, includeCash: true, CancellationToken.None)).People);

        Assert.Null(me.CheckingBalance);
        Assert.Equal(500m, me.CardsOwed!.Value.ToDecimal());
        Assert.Equal(3000m - 700m, me.LeftAfterBills.ToDecimal());   // planned income minus spending
    }
}
