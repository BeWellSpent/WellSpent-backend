using AutoMapper;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Budgets;
using WellSpent.Application.Budgets.SetBudgetPeriodSettings;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Tests.Budgets;

public sealed class PeriodModeTests
{
    private static IncomeSource Source(int day, decimal amount, bool starts = false, string frequency = "monthly") => new()
    {
        Id = 1, Name = "Salary", PaymentFrequency = frequency, AnchorDate = new DateOnly(2026, 1, day), DefaultAmount = amount, StartsPeriod = starts,
    };

    // ── Close-by date ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("2026-10-29", 1, "2026-11-30")] // the usual period: the 1st nearest a month out is Dec 1
    [InlineData("2026-11-26", 1, "2026-12-31")] // an early start still ends on the next month's last day, not 5 days later
    [InlineData("2026-11-01", 1, "2026-11-30")]
    [InlineData("2026-01-30", 31, "2026-02-27")] // 31 = last day, clamped to a short month (Feb 28 is the close-by date)
    public void CloseByEnd_IsTheDayBeforeTheCloseByDateNearestOneMonthOut(string start, int closeDay, string expectedEnd) =>
        Assert.Equal(DateOnly.Parse(expectedEnd), IncomePeriodDates.CloseByEnd(DateOnly.Parse(start), closeDay));

    [Fact]
    public void ComputeNext_PaydaysMonthly_UsesTheCloseDay_NotTheSchedule()
    {
        var sources = new[] { Source(31, 4449m, starts: true) };

        var next = IncomePeriodDates.ComputeNext(sources, "monthly", new DateOnly(2026, 11, 25), closeDay: 1);

        Assert.Equal((new DateOnly(2026, 11, 26), new DateOnly(2026, 12, 31)), next);
    }

    [Fact]
    public void ComputeNext_NoCloseDay_PrefersTheFlaggedPayday()
    {
        // Paid on the 15th and the last day; only the last day is flagged as starting the budget.
        var sources = new[] { Source(15, 4449m), Source(31, 4449m, starts: true) };

        var next = IncomePeriodDates.ComputeNext(sources, "monthly", new DateOnly(2026, 9, 30));

        // Oct 31 is a Saturday, so the last-day payday lands on Friday the 30th and the period ends the day before.
        Assert.Equal((new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 29)), next);
    }

    // ── Qualifying paycheck ─────────────────────────────────────────────────

    [Theory]
    [InlineData("2026-11-26", 3732.93, true)]  // Monica's early Thanksgiving paycheck
    [InlineData("2026-11-26", 147.58, false)]  // a small split deposit
    [InlineData("2026-11-26", 2775.00, true)]  // exactly 75% of $3,700 is the floor
    [InlineData("2026-11-26", 2774.99, false)]
    [InlineData("2026-11-13", 3700, false)]    // the mid-month paycheck
    [InlineData("2026-11-20", 3700, true)]     // 10 days before the expected date is the earliest that counts
    [InlineData("2026-11-19", 3700, false)]
    [InlineData("2026-10-29", 3700, false)]    // the period's own start day can't close it
    public void QualifiesAsStartingPaycheck_AmountAndWindow(string date, double amount, bool expected)
    {
        var person = new[] { Source(31, 3700m, starts: true), Source(15, 3700m) };

        Assert.Equal(expected, IncomePeriodDates.QualifiesAsStartingPaycheck(person, DateOnly.Parse(date), (decimal)amount, new DateOnly(2026, 10, 29), "monthly"));
    }

    [Fact]
    public void QualifiesAsStartingPaycheck_WithNoFlaggedPayday_OnlyTheOneNearestTheNextCycleStarts()
    {
        var person = new[] { Source(31, 3700m), Source(15, 3700m) };

        Assert.True(IncomePeriodDates.QualifiesAsStartingPaycheck(person, new DateOnly(2026, 11, 28), 3700m, new DateOnly(2026, 10, 29), "monthly"));
        Assert.False(IncomePeriodDates.QualifiesAsStartingPaycheck(person, new DateOnly(2026, 11, 13), 3700m, new DateOnly(2026, 10, 29), "monthly"));
    }

    [Fact]
    public void QualifiesAsStartingPaycheck_PersonWithNoSchedule_NeverStartsAPeriod() =>
        Assert.False(IncomePeriodDates.QualifiesAsStartingPaycheck([], new DateOnly(2026, 11, 26), 3700m, new DateOnly(2026, 10, 29), "monthly"));

    // ── Calendar mode ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("2026-12-01", "2026-12-31")] // a clean month
    [InlineData("2026-11-26", "2026-12-31")] // 5 days left in the month: runs through the next one instead
    [InlineData("2026-11-10", "2026-11-30")] // 21 days left is enough
    [InlineData("2026-11-16", "2026-11-30")] // exactly 15 days left is enough
    [InlineData("2026-11-17", "2026-12-31")]
    public void CalendarNext_NeverLeavesATinyTransitionPeriod(string start, string expectedEnd)
    {
        var prevEnd = DateOnly.Parse(start).AddDays(-1);

        Assert.Equal(DateOnly.Parse(expectedEnd), BudgetPeriodDates.ComputeNext("monthly", prevEnd).End);
    }

    // ── Savings dates inside a period that spans two months ─────────────────

    [Theory]
    [InlineData(1, "2026-12-01")]
    [InlineData(2, "2026-12-02")]
    [InlineData(17, "2026-12-17")]
    [InlineData(31, "2026-11-30")] // clamped to the shorter month, which falls inside the period
    public void SavingsDateInPeriod_PicksTheOccurrenceInsideTheRange(int day, string expected) =>
        Assert.Equal(DateOnly.Parse(expected), SavingsTransactionSpawning.DateInPeriod(day, new DateOnly(2026, 11, 26), new DateOnly(2026, 12, 31)));

    // ── Settings command ────────────────────────────────────────────────────

    private static (SetBudgetPeriodSettingsCommandHandler Handler, IBudgetProfileRepository Profiles, BudgetProfile Profile, Guid AdminId) Settings(string cycle = "monthly")
    {
        var profiles = Substitute.For<IBudgetProfileRepository>();
        var adminId = Guid.NewGuid();
        var profile = new BudgetProfile { Id = Guid.NewGuid(), UserId = adminId, Name = "x", Cycle = cycle };
        profiles.GetByIdAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(profile);
        profiles.ListIncomeSourcesAsync(profile.Id, Arg.Any<CancellationToken>()).Returns([Source(31, 4449m, starts: true), Source(15, 4449m)]);
        profiles.GetLatestPeriodAsync(profile.Id, Arg.Any<CancellationToken>())
            .Returns(new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = profile.Id, StartDate = new DateOnly(2026, 11, 26), EndDate = new DateOnly(2026, 12, 31) });
        profiles.SetPeriodSettingsAsync(profile.Id, Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(ci => profile);
        var mapper = new MapperConfiguration(c => c.AddProfile<BudgetMappingProfile>(), NullLoggerFactory.Instance).CreateMapper();
        return (new SetBudgetPeriodSettingsCommandHandler(new BudgetAccessGuard(profiles), profiles, mapper, NullLogger<SetBudgetPeriodSettingsCommandHandler>.Instance), profiles, profile, adminId);
    }

    [Fact]
    public async Task Settings_Paydays_DefaultsTheCloseDayToTheDayAfterTheStartingPayday_AndMarksTheOpenPeriodProvisional()
    {
        var (handler, profiles, profile, adminId) = Settings();

        await handler.Handle(new SetBudgetPeriodSettingsCommand(adminId, profile.Id, "paydays", null), CancellationToken.None);

        await profiles.Received().SetPeriodSettingsAsync(profile.Id, "paydays", 1, Arg.Any<CancellationToken>()); // payday 31 wraps to the 1st
        await profiles.Received().UpdatePeriodDatesAsync(Arg.Any<Guid>(), new DateOnly(2026, 11, 26), new DateOnly(2026, 12, 31), false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Settings_Calendar_ClearsTheCloseDay_AndConfirmsTheOpenPeriod()
    {
        var (handler, profiles, profile, adminId) = Settings();

        await handler.Handle(new SetBudgetPeriodSettingsCommand(adminId, profile.Id, "calendar", null), CancellationToken.None);

        await profiles.Received().SetPeriodSettingsAsync(profile.Id, "calendar", null, Arg.Any<CancellationToken>());
        await profiles.Received().UpdatePeriodDatesAsync(Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), true, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("monthly", "calendar", 5)]   // a close day means nothing in calendar mode
    [InlineData("weekly", "paydays", 5)]     // nor on a weekly budget
    [InlineData("monthly", "paydays", 32)]
    [InlineData("monthly", "paydays", 0)]
    [InlineData("monthly", "sometimes", null)]
    public async Task Settings_RejectsInvalidCombinations(string cycle, string mode, int? closeDay)
    {
        var (handler, _, profile, adminId) = Settings(cycle);

        await Assert.ThrowsAsync<AppValidationException>(() =>
            handler.Handle(new SetBudgetPeriodSettingsCommand(adminId, profile.Id, mode, closeDay), CancellationToken.None));
    }

    [Fact]
    public async Task Settings_NonAdmin_IsForbidden()
    {
        var (handler, profiles, profile, _) = Settings();
        var stranger = Guid.NewGuid();
        profiles.GetPersonByUserIdAsync(profile.Id, stranger, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 9, BudgetProfileId = profile.Id, UserId = stranger, Role = "collaborator" });

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            handler.Handle(new SetBudgetPeriodSettingsCommand(stranger, profile.Id, "paydays", null), CancellationToken.None));
    }
}
