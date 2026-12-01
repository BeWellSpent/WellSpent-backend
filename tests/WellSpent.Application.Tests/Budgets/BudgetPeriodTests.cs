using AutoMapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Budgets;
using WellSpent.Application.Budgets.CreateBudgetPeriod;
using WellSpent.Application.Budgets.GetBudgetPeriod;
using WellSpent.Application.Budgets.ListBudgetPeriods;
using WellSpent.Application.Common;
using WellSpent.Application.Configuration;
using WellSpent.Application.Notifications;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Budgets;

public sealed class BudgetPeriodDatesTests
{
    [Theory]
    [InlineData("weekly", "2026-01-05", "2026-01-11")]
    [InlineData("bi_weekly", "2026-01-05", "2026-01-18")]
    [InlineData("yearly", "2026-06-15", "2026-12-31")]
    [InlineData("monthly", "2026-02-10", "2026-02-28")]
    public void ComputeFirst_MatchesGoFormula(string cycle, string todayStr, string expectedEndStr)
    {
        var today = DateOnly.Parse(todayStr);
        var (start, end) = BudgetPeriodDates.ComputeFirst(cycle, today);

        var expectedStart = cycle switch
        {
            "yearly" => new DateOnly(today.Year, 1, 1),
            "monthly" => new DateOnly(today.Year, today.Month, 1),
            _ => today,
        };
        Assert.Equal(expectedStart, start);
        Assert.Equal(DateOnly.Parse(expectedEndStr), end);
    }

    [Fact]
    public void ComputeNext_StartsDayAfterPreviousEnd()
    {
        var (start, end) = BudgetPeriodDates.ComputeNext("monthly", new DateOnly(2026, 1, 31));

        Assert.Equal(new DateOnly(2026, 2, 1), start);
        Assert.Equal(new DateOnly(2026, 2, 28), end);
    }

    [Fact]
    public void ComputeFirst_MonthlyLeapFebruary()
    {
        var (_, end) = BudgetPeriodDates.ComputeFirst("monthly", new DateOnly(2028, 2, 5));
        Assert.Equal(new DateOnly(2028, 2, 29), end);
    }
}

public sealed class BudgetPeriodRolloverTests
{
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly IFixedExpenseRepository _fixedExpenses = Substitute.For<IFixedExpenseRepository>();
    private readonly IBudgetPeriodPlanRepository _plans = Substitute.For<IBudgetPeriodPlanRepository>();
    private TaxReserveRecalculator TaxReserve => new(_profiles, _users, NullLogger<TaxReserveRecalculator>.Instance);
    private PeriodPlanSnapshotter Snapshotter => new(_profiles, _transactions, Substitute.For<IExpenseAllocationRepository>(), _fixedExpenses, _plans, NullLogger<PeriodPlanSnapshotter>.Instance);

    public BudgetPeriodRolloverTests()
    {
        _fixedExpenses.ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _transactions.ListPaymentMethodsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _profiles.ListSavingsSourcesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
    }

    private Task<BudgetPeriod> CreateNextPeriod(BudgetProfile profile) =>
        BudgetPeriodRollover.CreateNextPeriodAsync(_profiles, _transactions, _fixedExpenses, TaxReserve, Snapshotter, NullLogger.Instance, profile, CancellationToken.None);

    [Fact]
    public async Task NoExistingPeriod_CreatesFirstPeriod_DoesNotArchiveAnything()
    {
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPeriod>(new NotFoundException("budget_period", "latest")));
        _profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetPeriod>());
        _profiles.ListIncomeSourcesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);

        var period = await CreateNextPeriod(profile);

        Assert.Equal(profile.Id, period.BudgetProfileId);
        Assert.False(period.NeedsReview);
        await _profiles.DidNotReceive().ArchivePeriodAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LatestPeriodStillActive_IsIdempotent_ReturnsLatestWithoutCreating()
    {
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" };
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var latest = new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = profile.Id, StartDate = today, EndDate = today.AddDays(10) };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(latest);

        var period = await CreateNextPeriod(profile);

        Assert.Equal(latest.Id, period.Id);
        await _profiles.DidNotReceive().CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EndedPeriod_SnapshotsItsPlanBeforeCycling()
    {
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" };
        var ended = new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = profile.Id, StartDate = new DateOnly(2020, 1, 1), EndDate = new DateOnly(2020, 1, 31) };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(ended);
        _profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetPeriod>());
        _profiles.ListIncomeSourcesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);

        await CreateNextPeriod(profile);

        await _plans.Received(1).AddRangeAsync(Arg.Any<IReadOnlyCollection<BudgetPeriodPlan>>(), Arg.Any<CancellationToken>());
        await _plans.Received(1).ExistsAsync(ended.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ActivePeriod_TakesNoSnapshot()
    {
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" };
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = profile.Id, StartDate = today, EndDate = today.AddDays(10) });

        await CreateNextPeriod(profile);

        await _plans.DidNotReceive().ExistsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SecondCycleEver_PreviousPeriodStaysEditable_NothingArchived()
    {
        // Only one prior period exists (this is the second cycle ever) —
        // there's nothing older than it to archive, and it becomes "previous"
        // rather than being archived itself.
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" };
        var ended = new BudgetPeriod
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id,
            StartDate = new DateOnly(2020, 1, 1), EndDate = new DateOnly(2020, 1, 31),
        };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(ended);
        _profiles.ListPeriodsAsync(profile.Id, Arg.Any<CancellationToken>()).Returns([ended]);
        _profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetPeriod>());
        _profiles.ListIncomeSourcesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);

        var period = await CreateNextPeriod(profile);

        Assert.Equal(new DateOnly(2020, 2, 1), period.StartDate);
        Assert.True(period.NeedsReview);
        await _profiles.DidNotReceive().ArchivePeriodAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ThirdCycleEver_ArchivesOnlyTheOlderPeriod_NotThePreviousOne()
    {
        // Two prior periods exist — the one two cycles back archives, the
        // one immediately before (now "previous") stays editable.
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" };
        var older = new BudgetPeriod
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id,
            StartDate = new DateOnly(2019, 12, 1), EndDate = new DateOnly(2019, 12, 31),
        };
        var latest = new BudgetPeriod
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id,
            StartDate = new DateOnly(2020, 1, 1), EndDate = new DateOnly(2020, 1, 31),
        };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(latest);
        _profiles.ListPeriodsAsync(profile.Id, Arg.Any<CancellationToken>()).Returns([latest, older]);
        _profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetPeriod>());
        _profiles.ListIncomeSourcesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);

        var period = await CreateNextPeriod(profile);

        Assert.Equal(new DateOnly(2020, 2, 1), period.StartDate);
        await _profiles.Received(1).ArchivePeriodAsync(older.Id, Arg.Any<CancellationToken>());
        await _profiles.DidNotReceive().ArchivePeriodAsync(latest.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EndedPeriod_PreFillsRecurringIncomeSourcesOnly()
    {
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" };
        var ended = new BudgetPeriod
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id,
            StartDate = new DateOnly(2020, 1, 1), EndDate = new DateOnly(2020, 1, 31),
        };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(ended);
        _profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetPeriod>());
        _profiles.ListIncomeSourcesAsync(profile.Id, Arg.Any<CancellationToken>()).Returns([
            new IncomeSource { Id = 1, BudgetProfileId = profile.Id, Name = "Salary", Recurring = true, DefaultAmount = 5000m },
            new IncomeSource { Id = 2, BudgetProfileId = profile.Id, Name = "Freelance", Recurring = false, DefaultAmount = 1000m },
        ]);
        _profiles.CreateIncomeEntryAsync(Arg.Any<IncomeEntry>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<IncomeEntry>());

        await CreateNextPeriod(profile);

        await _profiles.Received(1).CreateIncomeEntryAsync(Arg.Is<IncomeEntry>(e => e.IncomeSourceId == 1), Arg.Any<CancellationToken>());
        await _profiles.DidNotReceive().CreateIncomeEntryAsync(Arg.Is<IncomeEntry>(e => e.IncomeSourceId == 2), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EndedPeriod_SpawnedBillsCarryTheirTemplatesFlow()
    {
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = profile.Id, StartDate = new DateOnly(2020, 1, 1), EndDate = new DateOnly(2020, 1, 31) });
        _profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetPeriod>());
        _profiles.ListIncomeSourcesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        var rentByZelle = new WellSpent.Domain.Entities.FixedExpense
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id, Name = "Rent", PlannedAmount = 1850m,
            DayOfMonth = 1, IntervalMonths = 1, CreatedAt = new DateTime(2020, 1, 1), Flow = TransactionFlow.Transfer,
        };
        var gym = new WellSpent.Domain.Entities.FixedExpense
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id, Name = "Gym", PlannedAmount = 40m,
            DayOfMonth = 1, IntervalMonths = 1, CreatedAt = new DateTime(2020, 1, 1),
        };
        _fixedExpenses.ListAsync(profile.Id, Arg.Any<CancellationToken>()).Returns([rentByZelle, gym]);
        _fixedExpenses.HasTransactionOnDateAsync(Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(false);

        await CreateNextPeriod(profile);

        await _transactions.Received(1).CreateTransactionAsync(
            Arg.Is<WellSpent.Domain.Entities.Transaction>(t => t.FixedExpenseId == rentByZelle.Id && t.Flow == TransactionFlow.Transfer), Arg.Any<CancellationToken>());
        await _transactions.Received(1).CreateTransactionAsync(
            Arg.Is<WellSpent.Domain.Entities.Transaction>(t => t.FixedExpenseId == gym.Id && t.Flow == TransactionFlow.Spend), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EndedPeriod_SpawnsDueFixedExpense_SkipsNotYetDue()
    {
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" };
        var ended = new BudgetPeriod
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id,
            StartDate = new DateOnly(2020, 1, 1), EndDate = new DateOnly(2020, 1, 31),
        };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(ended);
        _profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetPeriod>());
        _profiles.ListIncomeSourcesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        var due = new WellSpent.Domain.Entities.FixedExpense
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id, Name = "Rent", PlannedAmount = 1200m,
            DayOfMonth = 1, IntervalMonths = 1, CreatedAt = new DateTime(2020, 1, 1),
        };
        var quarterly = new WellSpent.Domain.Entities.FixedExpense
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id, Name = "Insurance", PlannedAmount = 300m,
            DayOfMonth = 1, IntervalMonths = 3, CreatedAt = new DateTime(2020, 1, 15),
        };
        _fixedExpenses.ListAsync(profile.Id, Arg.Any<CancellationToken>()).Returns([due, quarterly]);
        _fixedExpenses.HasTransactionOnDateAsync(Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(false);

        await CreateNextPeriod(profile);

        await _transactions.Received(1).CreateTransactionAsync(
            Arg.Is<WellSpent.Domain.Entities.Transaction>(t => t.FixedExpenseId == due.Id), Arg.Any<CancellationToken>());
        await _transactions.DidNotReceive().CreateTransactionAsync(
            Arg.Is<WellSpent.Domain.Entities.Transaction>(t => t.FixedExpenseId == quarterly.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EndedPeriod_DeactivatesExpiredFixedExpense()
    {
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" };
        var ended = new BudgetPeriod
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id,
            StartDate = new DateOnly(2020, 1, 1), EndDate = new DateOnly(2020, 1, 31),
        };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(ended);
        _profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetPeriod>());
        _profiles.ListIncomeSourcesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        var expired = new WellSpent.Domain.Entities.FixedExpense
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id, Name = "Loan", PlannedAmount = 500m,
            DayOfMonth = 1, IntervalMonths = 1, CreatedAt = new DateTime(2019, 1, 1), EndDate = new DateOnly(2020, 1, 15),
        };
        _fixedExpenses.ListAsync(profile.Id, Arg.Any<CancellationToken>()).Returns([expired]);

        await CreateNextPeriod(profile);

        await _fixedExpenses.Received(1).DeactivateAsync(expired.Id, profile.Id, Arg.Any<CancellationToken>());
        await _transactions.DidNotReceive().CreateTransactionAsync(Arg.Any<WellSpent.Domain.Entities.Transaction>(), Arg.Any<CancellationToken>());
    }

    // ── #105: income-defined period boundaries wired into rollover ─────────

    [Fact]
    public async Task NoIncomeSources_FirstPeriod_MatchesCalendarFallbackExactly()
    {
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly" };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPeriod>(new NotFoundException("budget_period", "latest")));
        _profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetPeriod>());
        _profiles.ListIncomeSourcesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);

        var period = await CreateNextPeriod(profile);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var expected = BudgetPeriodDates.ComputeFirst(profile.Cycle, today);
        Assert.Equal(expected.Start, period.StartDate);
        Assert.Equal(expected.End, period.EndDate);
    }

    [Fact]
    public async Task RegularIncomeSource_NextPeriod_UsesIncomeDefinedBoundaryNotCalendar()
    {
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly", PeriodMode = "paydays" };
        var ended = new BudgetPeriod
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id,
            StartDate = new DateOnly(2026, 9, 30), EndDate = new DateOnly(2026, 10, 30),
        };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(ended);
        _profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetPeriod>());
        _profiles.ListIncomeSourcesAsync(profile.Id, Arg.Any<CancellationToken>()).Returns([
            new IncomeSource { Id = 1, BudgetProfileId = profile.Id, Name = "Salary", PaymentFrequency = "monthly", AnchorDate = new DateOnly(2026, 10, 31) },
        ]);

        var period = await CreateNextPeriod(profile);

        // #100's worked example: calendar-month fallback would give (Nov 1, Nov 30) — the
        // schedule instead governs, giving (Oct 31, Nov 29).
        Assert.Equal(new DateOnly(2026, 10, 31), period.StartDate);
        Assert.Equal(new DateOnly(2026, 11, 29), period.EndDate);
    }

    [Fact]
    public async Task SupersededScheduleVersion_NextPeriod_ResolvesTheVersionInForceAtThatBoundary()
    {
        // Old version governed up to (exclusive) Dec 1; new version takes over from Dec 1.
        // The boundary being computed here (prevEnd = Oct 30) falls under the old version —
        // passing the full unfiltered history (not just the "current" row) is what lets the
        // calculator's own point-in-time check resolve that correctly.
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "x", Cycle = "monthly", PeriodMode = "paydays" };
        var ended = new BudgetPeriod
        {
            Id = Guid.NewGuid(), BudgetProfileId = profile.Id,
            StartDate = new DateOnly(2026, 9, 30), EndDate = new DateOnly(2026, 10, 30),
        };
        _profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(ended);
        _profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetPeriod>());
        _profiles.ListIncomeSourcesAsync(profile.Id, Arg.Any<CancellationToken>()).Returns([
            new IncomeSource
            {
                Id = 1, BudgetProfileId = profile.Id, Name = "Salary", PaymentFrequency = "monthly",
                AnchorDate = new DateOnly(2026, 10, 31), EffectiveTo = new DateOnly(2026, 12, 1),
            },
            new IncomeSource
            {
                Id = 2, BudgetProfileId = profile.Id, Name = "Salary", PaymentFrequency = "monthly",
                AnchorDate = new DateOnly(2026, 10, 28), EffectiveFrom = new DateOnly(2026, 12, 1),
            },
        ]);

        var period = await CreateNextPeriod(profile);

        // If the old (superseded) row had been filtered out before reaching the calculator,
        // neither row would qualify for Oct 31 and this would fall back to the calendar
        // instead: (Nov 1, Nov 30).
        Assert.Equal(new DateOnly(2026, 10, 31), period.StartDate);
        Assert.Equal(new DateOnly(2026, 11, 29), period.EndDate);
    }
}

public sealed class CreateBudgetPeriodCommandHandlerTests
{
    [Fact]
    public async Task NonAdmin_ThrowsForbidden()
    {
        var profiles = Substitute.For<IBudgetProfileRepository>();
        var users = Substitute.For<IUserRepository>();
        var transactions = Substitute.For<ITransactionRepository>();
        var fixedExpenses = Substitute.For<IFixedExpenseRepository>();
        var profileId = Guid.NewGuid();
        var viewerId = Guid.NewGuid();
        profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = Guid.NewGuid(), Name = "x" });
        profiles.GetPersonByUserIdAsync(profileId, viewerId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 1, BudgetProfileId = profileId, UserId = viewerId, Role = "viewer" });
        var mapper = new MapperConfiguration(cfg => cfg.AddProfile<BudgetMappingProfile>(), NullLoggerFactory.Instance).CreateMapper();
        var taxReserve = new TaxReserveRecalculator(profiles, users, NullLogger<TaxReserveRecalculator>.Instance);
        var notifications = new NotificationDispatcher(
            Substitute.For<INotificationRepository>(), profiles, users, Substitute.For<IPushSender>(), transactions,
            Substitute.For<IExpenseAllocationRepository>(), Substitute.For<IEmailSender>(),
            Options.Create(new AuthOptions()), NullLogger<NotificationDispatcher>.Instance);

        await Assert.ThrowsAsync<ForbiddenException>(() => new CreateBudgetPeriodCommandHandler(
            new BudgetAccessGuard(profiles), profiles, transactions, fixedExpenses, taxReserve,
            new PeriodPlanSnapshotter(profiles, transactions, Substitute.For<IExpenseAllocationRepository>(), fixedExpenses, Substitute.For<IBudgetPeriodPlanRepository>(), NullLogger<PeriodPlanSnapshotter>.Instance),
            notifications, mapper, NullLogger<CreateBudgetPeriodCommandHandler>.Instance)
            .Handle(new CreateBudgetPeriodCommand(viewerId, profileId), CancellationToken.None));
    }
}

public sealed class ListAndGetBudgetPeriodTests
{
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private static readonly IMapper Mapper = new MapperConfiguration(
        cfg => cfg.AddProfile<BudgetMappingProfile>(), NullLoggerFactory.Instance).CreateMapper();

    [Fact]
    public async Task ListBudgetPeriods_NonMember_Throws()
    {
        var profileId = Guid.NewGuid();
        var strangerId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = Guid.NewGuid(), Name = "x" });
        _profiles.GetPersonByUserIdAsync(profileId, strangerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPerson>(new NotFoundException("budget_person", strangerId.ToString())));

        await Assert.ThrowsAsync<NotFoundException>(() => new ListBudgetPeriodsQueryHandler(new BudgetAccessGuard(_profiles), _profiles, Mapper)
            .Handle(new ListBudgetPeriodsQuery(strangerId, profileId), CancellationToken.None));
    }

    [Fact]
    public async Task GetBudgetPeriod_ResolvesProfileFromPeriod_ChecksMembership()
    {
        var profileId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        _profiles.GetPeriodByIdAsync(periodId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = periodId, BudgetProfileId = profileId });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = ownerId, Name = "x" });

        var result = await new GetBudgetPeriodQueryHandler(new BudgetAccessGuard(_profiles), _profiles, Mapper)
            .Handle(new GetBudgetPeriodQuery(ownerId, periodId), CancellationToken.None);

        Assert.Equal(periodId, result.Id);
    }
}
