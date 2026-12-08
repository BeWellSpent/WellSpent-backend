using NSubstitute;
using WellSpent.Application.Common;
using WellSpent.Application.Reports;
using WellSpent.Application.Reports.GetCategoryTrends;
using WellSpent.Application.Reports.GetPlanScorecard;
using Microsoft.Extensions.Logging.Abstractions;
using WellSpent.Application.FixedExpenses.GetFixedExpenseProjection;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using Xunit;

namespace WellSpent.Application.Tests.Reports;

public sealed class ReportQueryTests
{
    private const int GroceriesId = 1, RentId = 2, Me = 1, Sam = 2;
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly IExpenseAllocationRepository _allocations = Substitute.For<IExpenseAllocationRepository>();
    private readonly IFixedExpenseRepository _fixedExpenses = Substitute.For<IFixedExpenseRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IBudgetPeriodPlanRepository _plans = Substitute.For<IBudgetPeriodPlanRepository>();
    private readonly Guid _profileId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _myCard = Guid.NewGuid();
    private readonly Guid _samCard = Guid.NewGuid();
    private readonly List<BudgetPeriod> _periods;

    public ReportQueryTests()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        // Six started monthly periods plus one in the future, which no report may include.
        _periods = Enumerable.Range(-5, 7).Select(offset =>
        {
            var start = new DateOnly(today.Year, today.Month, 1).AddMonths(offset);
            return new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = _profileId, StartDate = start, EndDate = start.AddMonths(1).AddDays(-1) };
        }).ToList();

        _profiles.GetByIdAsync(_profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = _profileId, UserId = _userId, Name = "B", Cycle = "monthly" });
        _profiles.ListPeriodsAsync(_profileId, Arg.Any<CancellationToken>()).Returns(_periods);
        _transactions.ListSystemCategoriesAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<string, int>());
        _profiles.ListPeopleAsync(_profileId, Arg.Any<CancellationToken>()).Returns([
            new BudgetPerson { Id = Me, BudgetProfileId = _profileId, Role = "admin" },
            new BudgetPerson { Id = Sam, BudgetProfileId = _profileId, Role = "collaborator" },
        ]);
        _allocations.ListAsync(_profileId, Arg.Any<CancellationToken>()).Returns([]);
        _profiles.ListSavingsSourcesAsync(_profileId, Arg.Any<CancellationToken>()).Returns([]);
        _profiles.ListIncomeSourcesAsync(_profileId, Arg.Any<CancellationToken>()).Returns([
            new IncomeSource { BudgetProfileId = _profileId, Name = "Mine", DefaultAmount = 3000m, BudgetPersonId = Me },
            new IncomeSource { BudgetProfileId = _profileId, Name = "Sam", DefaultAmount = 1000m, BudgetPersonId = Sam },
        ]);
        _profiles.ListIncomeEntriesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _transactions.ListPaymentMethodsAsync(_profileId, Arg.Any<CancellationToken>()).Returns([
            new PaymentMethod { Id = _myCard, Name = "Mine", BudgetPersonId = Me },
            new PaymentMethod { Id = _samCard, Name = "Sam's", BudgetPersonId = Sam },
        ]);
        _fixedExpenses.ListAsync(_profileId, Arg.Any<CancellationToken>()).Returns([]);
        _transactions.ListTransactionsAsync(Arg.Any<Guid>(), null, null, null, Arg.Any<CancellationToken>()).Returns([]);
        SetPlan("pro");
    }

    private void SetPlan(string plan) =>
        _users.GetByIdAsync(_userId, Arg.Any<CancellationToken>()).Returns(new User { Id = _userId, Email = "u@example.com", Plan = plan });

    private BudgetPeriod Started(int indexFromEnd) => _periods[_periods.Count - 2 - indexFromEnd];

    private readonly List<Transaction> _balanceRows = [];

    /// <summary>The period's rows; also what balances walk through, dated at its start and carrying a bank id unless given.</summary>
    private void Bills(BudgetPeriod period, params Transaction[] txs)
    {
        foreach (var tx in txs)
        {
            tx.Date ??= period.StartDate;
            tx.PlaidTransactionId ??= Guid.NewGuid().ToString();
        }
        _balanceRows.AddRange(txs);
        _transactions.ListTransactionsAsync(period.Id, null, null, null, Arg.Any<CancellationToken>()).Returns(txs.ToList());
        _transactions.ListBalanceRowsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(_balanceRows.ToList());
    }

    /// <summary>Income received (money in is stored negative), counted for the card's person.</summary>
    private Transaction Received(decimal amount, Guid card) =>
        new() { Id = Guid.NewGuid(), Amount = -amount, PlannedAmount = -amount, TransactionTypeId = 2, PaymentMethodId = card, Flow = TransactionFlow.Income };

    private Transaction Spent(int category, decimal amount, Guid card) =>
        new() { Id = Guid.NewGuid(), CategoryId = category, Amount = amount, PlannedAmount = amount, TransactionTypeId = 2, PaymentMethodId = card };

    private GetFixedExpenseProjectionQueryHandler Projection => new(new BudgetAccessGuard(_profiles), _fixedExpenses, _profiles, _users, NullLogger<GetFixedExpenseProjectionQueryHandler>.Instance);
    private GetPlanScorecardQueryHandler Scorecard => new(new BudgetAccessGuard(_profiles), _profiles, _transactions, _allocations, _fixedExpenses, _users, _plans, NullLogger<GetPlanScorecardQueryHandler>.Instance);
    private GetCategoryTrendsQueryHandler Trends => new(new BudgetAccessGuard(_profiles), _profiles, _transactions, _allocations, _fixedExpenses, _users);

    [Fact]
    public async Task Projection_Pro_GroupsEndingPlansByMonth_AndSkipsOpenEndedBills()
    {
        var loanEnd = DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(2);
        _fixedExpenses.ListAsync(_profileId, Arg.Any<CancellationToken>(), null).Returns([
            new FixedExpense { Id = Guid.NewGuid(), BudgetProfileId = _profileId, Name = "Car loan", PlannedAmount = 420m, TotalPayments = 36, EndDate = loanEnd, PaymentMethodId = _myCard },
            new FixedExpense { Id = Guid.NewGuid(), BudgetProfileId = _profileId, Name = "Phone", PlannedAmount = 30m, EndDate = loanEnd.AddDays(1 - loanEnd.Day), PaymentMethodId = _myCard },
            new FixedExpense { Id = Guid.NewGuid(), BudgetProfileId = _profileId, Name = "Ended", PlannedAmount = 99m, EndDate = loanEnd.AddMonths(-4), PaymentMethodId = _myCard },
            new FixedExpense { Id = Guid.NewGuid(), BudgetProfileId = _profileId, Name = "Rent", PlannedAmount = 1850m, PaymentMethodId = _myCard },
        ]);

        var result = await Projection.Handle(new GetFixedExpenseProjectionQuery(_userId, _profileId), CancellationToken.None);

        Assert.False(result.Locked);
        var drop = Assert.Single(result.Projection!);
        Assert.Equal(new DateOnly(loanEnd.Year, loanEnd.Month, 1), drop.EndsOn);
        Assert.Equal(450m, drop.Amount.ToDecimal());
        Assert.Equal(["Car loan", "Phone"], drop.Names);
    }

    [Fact]
    public async Task Projection_Free_IsLockedWithNoData()
    {
        SetPlan("free");

        var result = await Projection.Handle(new GetFixedExpenseProjectionQuery(_userId, _profileId), CancellationToken.None);

        Assert.True(result.Locked);
        Assert.Null(result.Projection);
        await _fixedExpenses.DidNotReceive().ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    [Fact]
    public async Task Projection_FocusedView_ListsOnlyTheCallersPlans()
    {
        _profiles.GetPersonByUserIdAsync(_profileId, _userId, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = Me, BudgetProfileId = _profileId, Role = "admin" });

        await Projection.Handle(new GetFixedExpenseProjectionQuery(_userId, _profileId, FocusedView: true), CancellationToken.None);

        await _fixedExpenses.Received(1).ListAsync(_profileId, Arg.Any<CancellationToken>(), Me);
    }

    [Fact]
    public async Task Trends_MoversCompareTheLatestFinishedPeriodWithTheAverageOfTheThreeBefore_NotTheOneJustStarted()
    {
        Bills(Started(4), Spent(GroceriesId, 600m, _myCard));
        Bills(Started(3), Spent(GroceriesId, 700m, _myCard));
        Bills(Started(2), Spent(GroceriesId, 800m, _myCard));
        Bills(Started(1), Spent(GroceriesId, 880m, _myCard), Spent(RentId, 5m, _samCard));
        Bills(Started(0), Spent(GroceriesId, 40m, _myCard)); // a period only just under way

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 5, null), CancellationToken.None);

        Assert.Equal(5, report.Periods.Count);
        Assert.True(report.Periods[^1].InProgress);
        Assert.False(report.Periods[^2].InProgress);
        Assert.Equal(Started(1).Id, report.MoversPeriodId);
        Assert.Equal(885m, report.Periods[^2].Total!.Value.ToDecimal());
        Assert.Equal(22.1, report.Periods[^2].TotalPercentOfIncome); // 885 of the 4000 planned
        var groceries = report.Movers.First();
        Assert.Equal(GroceriesId, groceries.CategoryId);
        Assert.Equal(880m, groceries.Current.ToDecimal());
        Assert.Equal(700m, groceries.Average.ToDecimal());
        Assert.Equal(180m, groceries.Delta.ToDecimal());
    }

    [Fact]
    public async Task Trends_Free_LocksOlderPeriods_ButMoversStillWork()
    {
        SetPlan("free");
        Bills(Started(1), Spent(GroceriesId, 100m, _myCard));
        Bills(Started(0), Spent(GroceriesId, 300m, _myCard));

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 6, null), CancellationToken.None);

        Assert.Equal([true, true, false, false, false, false], report.Periods.Select(p => p.Locked));
        Assert.All(report.Periods.Where(p => p.Locked), p => Assert.Empty(p.Categories));
        Assert.NotEmpty(report.Movers);
    }

    [Fact]
    public async Task Trends_PersonFilter_UsesOnlyTheirSpending()
    {
        Bills(Started(0), Spent(GroceriesId, 50m, _myCard), Spent(GroceriesId, 70m, _samCard));

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 1, Sam), CancellationToken.None);

        var current = Assert.Single(report.Periods);
        Assert.Equal(70m, current.Total!.Value.ToDecimal());
        Assert.Equal(70m, Assert.Single(current.Categories).Amount.ToDecimal());
        Assert.Equal(7.0, current.TotalPercentOfIncome); // 70 of Sam's 1000 planned
    }

    [Fact]
    public async Task Trends_WithoutAChecking_Balance_LeftKeepsTheBudgetRule()
    {
        // The two ended months count income actually received (here, the planned 3000 and 1000 did arrive); the current one stays planned.
        Bills(Started(2), Spent(GroceriesId, 4500m, _myCard), Received(3000m, _myCard), Received(1000m, _samCard)); // overspent: left -500
        Bills(Started(1), Spent(GroceriesId, 1000m, _myCard), Received(3000m, _myCard), Received(1000m, _samCard)); // left 3000
        Bills(Started(0), Spent(GroceriesId, 500m, _myCard));  // in progress, planned income: left 3500

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 3, null), CancellationToken.None);

        Assert.Equal([-500m, 3000m, 3500m], report.Periods.Select(p => p.LeftAfterBills!.Value.ToDecimal()));
        Assert.All(report.Periods, p => Assert.Null(p.CheckingBalance));
    }

    [Fact]
    public async Task Trends_EndedPeriod_WithNoIncomeReceived_IsAShortfall_NotPlannedIncome()
    {
        Bills(Started(1), Spent(GroceriesId, 55m, _samCard)); // ended: nothing was received, so Sam is 55 short, not 945 ahead
        Bills(Started(0), Spent(GroceriesId, 55m, _samCard)); // in progress: planned 1000 less 55

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 2, Sam), CancellationToken.None);

        Assert.Equal([-55m, 945m], report.Periods.Select(p => p.LeftAfterBills!.Value.ToDecimal()));
    }

    [Fact]
    public async Task Trends_LockedPeriodsHaveNoLeft_AndPersonFilterUsesTheirLeft()
    {
        SetPlan("free");
        Bills(Started(0), Spent(GroceriesId, 70m, _myCard), Spent(GroceriesId, 70m, _samCard));

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 6, Sam), CancellationToken.None);

        Assert.All(report.Periods.Where(p => p.Locked), p => Assert.Null(p.LeftAfterBills));
        Assert.Equal(930m, report.Periods[^1].LeftAfterBills!.Value.ToDecimal()); // Sam's 1000 less 70
    }

    private void Cards(params PaymentMethod[] cards) =>
        _transactions.ListPaymentMethodsAsync(_profileId, Arg.Any<CancellationToken>()).Returns(cards.ToList());

    private PaymentMethod Credit(Guid id, int person, decimal? owed, string? source) => new()
    {
        Id = id, Name = "Card", BudgetPersonId = person, PaymentTypeId = 2, BalanceOwed = owed, BalanceSource = source,
        // A bank's balance is today's; a manual one was entered at the oldest period's start.
        BalanceAsOf = owed is null ? null : source == "plaid" ? DateTimeOffset.UtcNow : new DateTimeOffset(_periods[0].StartDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
    };

    private Transaction Payment(decimal amount, Guid card) =>
        new() { Id = Guid.NewGuid(), CategoryId = 0, Amount = amount, PlannedAmount = amount, TransactionTypeId = 2, PaymentMethodId = card, Flow = TransactionFlow.Payment };

    [Fact]
    public async Task Trends_PlaidCard_WalksBackFromTheBanksBalance()
    {
        Cards(Credit(_myCard, Me, 1000m, "plaid"));
        Bills(Started(0), Spent(GroceriesId, 200m, _myCard));          // current period: +200
        Bills(Started(1), Payment(-600m, _myCard));                    // before it: -600

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 3, null), CancellationToken.None);

        var current = report.Periods[^1];
        Assert.Equal(1000m, current.CardsOwed!.Value.ToDecimal());
        Assert.Equal(800m, report.Periods[^2].CardsOwed!.Value.ToDecimal()); // 1000 less the current period's +200
        Assert.Equal(CardBalances.Ok, Assert.Single(current.Cards!).Status);
    }

    [Fact]
    public async Task Trends_ManualCardWithNoPaymentRecorded_WithholdsTheFigure()
    {
        Cards(Credit(_myCard, Me, 500m, "manual"));
        Bills(Started(0), Spent(GroceriesId, 200m, _myCard));

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 1, null), CancellationToken.None);

        var current = report.Periods[^1];
        Assert.Null(current.CardsOwed);
        var card = Assert.Single(current.Cards!);
        Assert.Equal((CardBalances.NoPayments, null), (card.Status, card.Owed));
    }

    [Fact]
    public async Task Trends_ManualCardWithAPayment_WalksForwardFromTheOpeningBalance()
    {
        Cards(Credit(_myCard, Me, 500m, "manual"));
        Bills(Started(1), Spent(GroceriesId, 300m, _myCard), Payment(-100m, _myCard));
        Bills(Started(0), Spent(GroceriesId, 50m, _myCard));

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 2, null), CancellationToken.None);

        Assert.Equal([700m, 750m], report.Periods.Select(p => p.CardsOwed!.Value.ToDecimal()));
    }

    [Fact]
    public async Task Trends_CardWithNoBalance_AsksForOne()
    {
        Cards(Credit(_myCard, Me, null, null));

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 1, null), CancellationToken.None);

        Assert.Null(report.Periods[^1].CardsOwed);
        Assert.Equal(CardBalances.SetBalance, Assert.Single(report.Periods[^1].Cards!).Status);
    }

    [Fact]
    public async Task Trends_CardPaidOff_DebtFromBeforeTheBudgetIsReportedApart()
    {
        Cards(Credit(_myCard, Me, 0m, "plaid"));
        Bills(Started(0), Spent(GroceriesId, 300m, _myCard), Payment(-428.081m, _myCard)); // 128.081 was on the card before any period

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 1, null), CancellationToken.None);

        var current = report.Periods[^1];
        Assert.Equal(128.081m, current.PaidBeforeTracking!.Value.ToDecimal());
        Assert.Equal(0m, current.PaidToEarlierMonths!.Value.ToDecimal());
    }

    [Fact]
    public async Task Trends_EndedPeriod_LeftIsCheckingMinusCardsOwedAtItsEnd()
    {
        var checking = new PaymentMethod { Id = Guid.NewGuid(), Name = "Checking", BudgetPersonId = Me, PaymentTypeId = 3, BalanceOwed = 1000m, BalanceAsOf = DateTimeOffset.UtcNow, BalanceSource = "plaid" };
        Cards(Credit(_myCard, Me, 0m, "plaid"), checking);
        Bills(Started(1), Spent(GroceriesId, 128.081m, _myCard));
        Bills(Started(0), Payment(-128.081m, _myCard));

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 2, Me), CancellationToken.None);

        var ended = report.Periods[^2];
        Assert.Equal(1000m, ended.CheckingBalance!.Value.ToDecimal());
        Assert.Equal(1000m - 128.081m, ended.LeftAfterBills!.Value.ToDecimal());
        Assert.Equal(128.081m, report.Periods[^1].PaidToEarlierMonths!.Value.ToDecimal());
    }

    [Fact]
    public async Task Trends_NoBalances_HaveNoCashFigures()
    {
        Cards(Credit(_myCard, Me, null, null));

        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 1, null), CancellationToken.None);

        Assert.Null(report.Periods[^1].CheckingBalance);
        Assert.Null(report.Periods[^1].PaidToEarlierMonths);
    }

    private void Saved(BudgetPeriod period, int category, decimal amount, int? person = null) =>
        _savedPlans.Add(new BudgetPeriodPlan { BudgetPeriodId = period.Id, CategoryId = category, BudgetPersonId = person, PlannedAmount = amount });

    private readonly List<BudgetPeriodPlan> _savedPlans = [];

    [Fact]
    public async Task Scorecard_ClosedPeriodsUseTheirSavedPlan_CurrentUsesToday()
    {
        _plans.ListAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(_savedPlans);
        _allocations.ListAsync(_profileId, Arg.Any<CancellationToken>()).Returns([
            new ExpenseAllocation { BudgetProfileId = _profileId, CategoryId = GroceriesId, BudgetPersonId = Me, PlannedAmount = 500m },
        ]);
        Saved(Started(2), GroceriesId, 400m); Bills(Started(2), Spent(GroceriesId, 450m, _myCard)); // over its own plan
        Saved(Started(1), GroceriesId, 900m); Bills(Started(1), Spent(GroceriesId, 450m, _myCard)); // within
        Bills(Started(0), Spent(GroceriesId, 100m, _myCard));

        var report = await Scorecard.Handle(new GetPlanScorecardQuery(_userId, _profileId, 4, null), CancellationToken.None);

        var (noPlan, over, within, now) = (report.Periods[0], report.Periods[1], report.Periods[2], report.Periods[3]);
        Assert.False(noPlan.PlanRecorded);
        Assert.Null(noPlan.OnPlan);
        Assert.False(over.OnPlan);
        Assert.Equal(400m, over.PlannedSpending!.Value.ToDecimal());
        Assert.True(within.OnPlan);
        Assert.Equal((1, 1), (within.CategoriesWithin, within.CategoriesPlanned));
        Assert.True(now.InProgress);
        Assert.Null(now.OnPlan); // not scored yet
        Assert.Equal(500m, now.PlannedSpending!.Value.ToDecimal());
        var groceries = Assert.Single(report.Current);
        Assert.Equal((500m, 100m), (groceries.Planned.ToDecimal(), groceries.Actual.ToDecimal()));
        Assert.Equal((1, 2, 1), (report.OnPlanCount, report.ScoredCount, report.Streak));
    }

    [Fact]
    public async Task Scorecard_PersonFilter_UsesTheirShareOfThePlan()
    {
        _plans.ListAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(_savedPlans);
        Saved(Started(1), GroceriesId, 600m); Saved(Started(1), GroceriesId, 100m, Sam);
        Bills(Started(1), Spent(GroceriesId, 150m, _samCard), Spent(GroceriesId, 50m, _myCard));

        var report = await Scorecard.Handle(new GetPlanScorecardQuery(_userId, _profileId, 2, Sam), CancellationToken.None);

        var closed = report.Periods[0];
        Assert.Equal((100m, 150m), (closed.PlannedSpending!.Value.ToDecimal(), closed.ActualSpending!.Value.ToDecimal()));
        Assert.False(closed.OnPlan);
    }

    [Fact]
    public async Task Scorecard_Free_LocksOlderPeriods()
    {
        SetPlan("free");
        _plans.ListAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(_savedPlans);

        var report = await Scorecard.Handle(new GetPlanScorecardQuery(_userId, _profileId, 6, null), CancellationToken.None);

        Assert.Equal([true, true, false, false, false, false], report.Periods.Select(p => p.Locked));
        Assert.All(report.Periods.Where(p => p.Locked), p => Assert.Null(p.ActualSpending));
    }

    [Fact]
    public async Task Trends_PeriodsCarryFlowTotals_ForThePersonFiltered()
    {
        Bills(Started(0),
            Spent(GroceriesId, 50m, _myCard),
            new Transaction { Id = Guid.NewGuid(), CategoryId = GroceriesId, Amount = -12m, TransactionTypeId = 2, PaymentMethodId = _myCard, Flow = TransactionFlow.Transfer },
            Spent(GroceriesId, 70m, _samCard));

        var everyone = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 1, null), CancellationToken.None);
        var sam = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 1, Sam), CancellationToken.None);

        var flows = Assert.Single(everyone.Periods).Flows!;
        Assert.Equal(120m, flows.Spent.ToDecimal()); // Spent() rows carry no flow: unsaved, read as spend
        Assert.Equal(12m, flows.TransfersIn.ToDecimal());
        Assert.Equal(70m, Assert.Single(sam.Periods).Flows!.Spent.ToDecimal());
    }

    [Fact]
    public async Task Trends_LockedPeriods_HaveNoFlowTotals()
    {
        SetPlan("free");
        var report = await Trends.Handle(new GetCategoryTrendsQuery(_userId, _profileId, 6, null), CancellationToken.None);
        Assert.All(report.Periods.Where(p => p.Locked), p => Assert.Null(p.Flows));
    }
}
