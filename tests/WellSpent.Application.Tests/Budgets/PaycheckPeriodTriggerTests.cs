using NSubstitute;
using WellSpent.Application.Budgets;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Tests.Budgets;

/// <summary>The paycheck trigger over an in-memory budget, shaped like the prod Thanksgiving case.</summary>
public sealed class PaycheckPeriodTriggerTests
{
    private static readonly Guid MauricioCard = Guid.NewGuid();
    private static readonly Guid MonicaCard = Guid.NewGuid();

    private sealed class World
    {
        public readonly IBudgetProfileRepository Profiles = Substitute.For<IBudgetProfileRepository>();
        public readonly ITransactionRepository Transactions = Substitute.For<ITransactionRepository>();
        public readonly IFixedExpenseRepository FixedExpenses = Substitute.For<IFixedExpenseRepository>();
        public readonly IUserRepository Users = Substitute.For<IUserRepository>();
        public readonly BudgetProfile Profile = new() { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "Main", Cycle = "monthly", PeriodMode = "paydays", PeriodCloseDay = 1 };
        public readonly List<BudgetPeriod> Periods = [];
        public readonly List<Transaction> Txs = [];
        public readonly PaycheckPeriodTrigger Trigger;

        public World(string mode = "paydays")
        {
            Profile.PeriodMode = mode;
            Profiles.GetByIdAsync(Profile.Id, Arg.Any<CancellationToken>()).Returns(_ => Profile);
            Profiles.GetPaymentMethodBudgetPersonIdAsync(MauricioCard, Arg.Any<CancellationToken>()).Returns(1);
            Profiles.GetPaymentMethodBudgetPersonIdAsync(MonicaCard, Arg.Any<CancellationToken>()).Returns(2);
            Profiles.ListIncomeSourcesAsync(Profile.Id, Arg.Any<CancellationToken>()).Returns(_ => Sources());
            Profiles.ListSavingsSourcesAsync(Profile.Id, Arg.Any<CancellationToken>()).Returns([]);
            Profiles.GetLatestPeriodAsync(Profile.Id, Arg.Any<CancellationToken>()).Returns(_ => Periods.OrderByDescending(p => p.StartDate).First());
            Profiles.ListPeriodsAsync(Profile.Id, Arg.Any<CancellationToken>()).Returns(_ => Periods.OrderByDescending(p => p.StartDate).ToList());
            Profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci =>
            {
                var p = ci.Arg<BudgetPeriod>();
                p.Id = Guid.NewGuid();
                Periods.Add(p);
                return p;
            });
            Profiles.UpdatePeriodDatesAsync(Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(ci =>
            {
                var p = Periods.Single(x => x.Id == ci.ArgAt<Guid>(0));
                p.StartDate = ci.ArgAt<DateOnly>(1);
                p.EndDate = ci.ArgAt<DateOnly>(2);
                p.EndConfirmed = ci.ArgAt<bool>(3);
                return Task.CompletedTask;
            });
            FixedExpenses.ListAsync(Profile.Id, Arg.Any<CancellationToken>()).Returns([]);
            Transactions.ListTransactionsAsync(Arg.Any<Guid>(), null, null, null, Arg.Any<CancellationToken>())
                .Returns(ci => Txs.Where(t => t.BudgetPeriodId == ci.ArgAt<Guid>(0)).ToList());
            Transactions.ReassignPeriodAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ci =>
            {
                Txs.Single(t => t.Id == ci.ArgAt<Guid>(0)).BudgetPeriodId = ci.ArgAt<Guid>(1);
                return Task.CompletedTask;
            });
            Transactions.DeleteTransactionAsync(Arg.Any<Guid>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>()).Returns(ci =>
            {
                Txs.RemoveAll(t => t.Id == ci.ArgAt<Guid>(0));
                return Task.CompletedTask;
            });
            Trigger = PaycheckTriggerFactory.Create(Profiles, Transactions, FixedExpenses, Users);
        }

        public BudgetPeriod AddPeriod(string start, string end, bool confirmed)
        {
            var p = new BudgetPeriod { Id = Guid.NewGuid(), BudgetProfileId = Profile.Id, StartDate = DateOnly.Parse(start), EndDate = DateOnly.Parse(end), EndConfirmed = confirmed };
            Periods.Add(p);
            return p;
        }

        public Transaction AddTx(BudgetPeriod period, string date, decimal amount, int type = 2, bool paid = false, bool overridden = false,
            Guid? fixedExpenseId = null, string flow = TransactionFlow.Spend, Guid? card = null)
        {
            var t = new Transaction
            {
                Id = Guid.NewGuid(), BudgetPeriodId = period.Id, Date = DateOnly.Parse(date), Amount = amount, TransactionTypeId = type,
                IsPaid = paid, PeriodOverridden = overridden, FixedExpenseId = fixedExpenseId, Flow = flow, PaymentMethodId = card ?? MauricioCard,
            };
            Txs.Add(t);
            return t;
        }

        public Transaction Paycheck(BudgetPeriod period, string date, decimal amount, Guid card) =>
            AddTx(period, date, -amount, flow: TransactionFlow.Income, card: card);

        private List<IncomeSource> Sources() =>
        [
            // Mauricio: last-day pay starts the period, the 15th doesn't.
            new() { Id = 1, BudgetProfileId = Profile.Id, BudgetPersonId = 1, Name = "Salary", PaymentFrequency = "monthly", AnchorDate = new DateOnly(2026, 1, 31), DefaultAmount = 4449m, StartsPeriod = true },
            new() { Id = 2, BudgetProfileId = Profile.Id, BudgetPersonId = 1, Name = "Salary", PaymentFrequency = "monthly", AnchorDate = new DateOnly(2026, 2, 15), DefaultAmount = 4449m },
            new() { Id = 3, BudgetProfileId = Profile.Id, BudgetPersonId = 2, Name = "Salary", PaymentFrequency = "monthly", AnchorDate = new DateOnly(2026, 1, 31), DefaultAmount = 3700m, StartsPeriod = true },
            new() { Id = 4, BudgetProfileId = Profile.Id, BudgetPersonId = 2, Name = "Salary", PaymentFrequency = "monthly", AnchorDate = new DateOnly(2026, 11, 15), DefaultAmount = 3700m },
        ];

        public int Count => Txs.Count;
        public decimal Sum => Txs.Sum(t => t.Amount);
    }

    private static World OpenNovember(out BudgetPeriod october)
    {
        var w = new World();
        october = w.AddPeriod("2026-10-29", "2026-11-30", confirmed: false);
        return w;
    }

    [Fact]
    public async Task StartingPaycheck_ClosesOpenPeriodTheDayBefore_AndStartsTheNextOnThatDate()
    {
        var w = OpenNovember(out var open);
        var deposit = w.Paycheck(open, "2026-11-26", 3732.93m, MonicaCard);

        var outcome = await w.Trigger.TryApplyAsync(w.Profile.Id, deposit, CancellationToken.None);

        Assert.Equal("closed", outcome.Result);
        var closed = w.Periods.Single(p => p.Id == open.Id);
        Assert.Equal(new DateOnly(2026, 11, 25), closed.EndDate);
        Assert.True(closed.EndConfirmed);
        var next = w.Periods.Single(p => p.Id != open.Id);
        Assert.Equal(new DateOnly(2026, 11, 26), next.StartDate);
        Assert.Equal(new DateOnly(2026, 12, 31), next.EndDate); // the close-by day (the 1st) nearest a month out
        Assert.False(next.EndConfirmed);
        Assert.Equal(next.Id, deposit.BudgetPeriodId);
    }

    [Fact]
    public async Task Close_MovesEverythingPastTheNewStart_ButNothingBefore_AndLosesNothing()
    {
        var w = OpenNovember(out var open);
        var before = w.AddTx(open, "2026-11-24", 40m);
        var paidBill = w.AddTx(open, "2026-11-28", 120m, type: 1, paid: true, fixedExpenseId: Guid.NewGuid());
        var unpaidBill = w.AddTx(open, "2026-11-27", 60m, type: 1, fixedExpenseId: Guid.NewGuid());
        var variable = w.AddTx(open, "2026-11-27", 15m);
        var deposit = w.Paycheck(open, "2026-11-26", 3732.93m, MonicaCard);
        var countBefore = w.Count;
        var sumBefore = w.Sum;

        var outcome = await w.Trigger.TryApplyAsync(w.Profile.Id, deposit, CancellationToken.None);

        var next = w.Periods.Single(p => p.Id != open.Id);
        Assert.Equal(open.Id, before.BudgetPeriodId);
        Assert.All(new[] { paidBill, unpaidBill, variable, deposit }, t => Assert.Equal(next.Id, t.BudgetPeriodId));
        Assert.Equal(4, outcome.Moved);
        Assert.Empty(outcome.Deleted);
        Assert.Equal(countBefore, w.Count);
        Assert.Equal(sumBefore, w.Sum);
    }

    [Fact]
    public async Task Close_LeavesManuallyMovedTransactionsWhereTheUserPutThem()
    {
        var w = OpenNovember(out var open);
        var pinned = w.AddTx(open, "2026-11-27", 30m, overridden: true);
        var deposit = w.Paycheck(open, "2026-11-26", 3732.93m, MonicaCard);

        var outcome = await w.Trigger.TryApplyAsync(w.Profile.Id, deposit, CancellationToken.None);

        Assert.Equal(open.Id, pinned.BudgetPeriodId);
        Assert.Equal(1, outcome.KeptOverridden);
    }

    [Fact]
    public async Task Close_DropsAnUnpaidBillThatAlreadyExistsInTheNewPeriod_OnlyAsATrueDuplicate()
    {
        var w = OpenNovember(out var open);
        var template = Guid.NewGuid();
        var unpaid = w.AddTx(open, "2026-11-27", 60m, type: 1, fixedExpenseId: template);
        var deposit = w.Paycheck(open, "2026-11-26", 3732.93m, MonicaCard);
        // The new period will already hold that template's bill for the same date — simulate it by pre-creating on create.
        w.Profiles.CreatePeriodAsync(Arg.Any<BudgetPeriod>(), Arg.Any<CancellationToken>()).Returns(ci =>
        {
            var p = ci.Arg<BudgetPeriod>();
            p.Id = Guid.NewGuid();
            w.Periods.Add(p);
            w.AddTx(p, "2026-11-27", 60m, type: 1, fixedExpenseId: template);
            return p;
        });
        var duplicateOfUnpaid = unpaid.Id;

        var outcome = await w.Trigger.TryApplyAsync(w.Profile.Id, deposit, CancellationToken.None);

        Assert.Equal([duplicateOfUnpaid], outcome.Deleted.ToList());
        Assert.Single(w.Txs, t => t.FixedExpenseId == template);
    }

    [Theory]
    [InlineData("2026-11-26", 147.58)]   // a small split deposit
    [InlineData("2026-11-13", 3700)]     // the mid-month paycheck, far too early to start the next period
    public async Task SmallOrEarlyDeposit_DoesNotCloseThePeriod(string date, double amount)
    {
        var w = OpenNovember(out var open);
        var deposit = w.Paycheck(open, date, (decimal)amount, MonicaCard);

        var outcome = await w.Trigger.TryApplyAsync(w.Profile.Id, deposit, CancellationToken.None);

        Assert.StartsWith("skipped", outcome.Result);
        Assert.Single(w.Periods);
        Assert.Equal(new DateOnly(2026, 11, 30), open.EndDate);
    }

    [Fact]
    public async Task SecondEarnersPaycheckAfterTheCloseDoesNotCloseAgain()
    {
        var w = OpenNovember(out var open);
        await w.Trigger.TryApplyAsync(w.Profile.Id, w.Paycheck(open, "2026-11-26", 3732.93m, MonicaCard), CancellationToken.None);
        var next = w.Periods.Single(p => p.Id != open.Id);
        var mauricio = w.Paycheck(next, "2026-11-28", 4445.11m, MauricioCard);

        var outcome = await w.Trigger.TryApplyAsync(w.Profile.Id, mauricio, CancellationToken.None);

        Assert.StartsWith("skipped", outcome.Result);
        Assert.Equal(2, w.Periods.Count);
        Assert.Equal(next.Id, mauricio.BudgetPeriodId);
    }

    [Fact]
    public async Task EarlierPaycheckSyncedLater_PullsTheBoundaryBack_AndExtendsTheEnd()
    {
        var w = new World();
        var previous = w.AddPeriod("2026-10-29", "2026-11-28", confirmed: true);
        var latest = w.AddPeriod("2026-11-29", "2026-12-29", confirmed: false);
        var onTheBoundary = w.AddTx(previous, "2026-11-28", 4445.11m, flow: TransactionFlow.Income);
        var deposit = w.Paycheck(previous, "2026-11-26", 3732.93m, MonicaCard);
        var countBefore = w.Count;

        var outcome = await w.Trigger.TryApplyAsync(w.Profile.Id, deposit, CancellationToken.None);

        Assert.Equal("moved_back", outcome.Result);
        Assert.Equal(new DateOnly(2026, 11, 25), previous.EndDate);
        Assert.Equal(new DateOnly(2026, 11, 26), latest.StartDate);
        Assert.Equal(new DateOnly(2026, 12, 31), latest.EndDate);
        Assert.Equal(latest.Id, deposit.BudgetPeriodId);
        Assert.Equal(latest.Id, onTheBoundary.BudgetPeriodId);
        Assert.Equal(countBefore, w.Count);
    }

    [Fact]
    public async Task LongPeriod_SpawnsEveryDueDateOfAMonthlyBill_NotJustTheFirst()
    {
        var w = OpenNovember(out var open);
        var helix = new FixedExpense
        {
            Id = Guid.NewGuid(), BudgetProfileId = w.Profile.Id, Name = "Helix", PlannedAmount = 131.58m, DayOfMonth = 29, IntervalMonths = 1,
            AnchorDate = new DateOnly(2026, 7, 29), CreatedAt = new DateTime(2026, 7, 6), IsActive = true,
        };
        w.FixedExpenses.ListAsync(w.Profile.Id, Arg.Any<CancellationToken>()).Returns([helix]);
        w.FixedExpenses.HasTransactionOnDateAsync(helix.Id, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(false);
        var deposit = w.Paycheck(open, "2026-11-26", 3732.93m, MonicaCard);

        await w.Trigger.TryApplyAsync(w.Profile.Id, deposit, CancellationToken.None);

        // The new period is Nov 26 – Dec 31: both Nov 29 and Dec 29 are owed.
        await w.Transactions.Received(1).CreateTransactionAsync(Arg.Is<Transaction>(t => t.FixedExpenseId == helix.Id && t.Date == new DateOnly(2026, 11, 29)), Arg.Any<CancellationToken>());
        await w.Transactions.Received(1).CreateTransactionAsync(Arg.Is<Transaction>(t => t.FixedExpenseId == helix.Id && t.Date == new DateOnly(2026, 12, 29)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DryRun_ReportsWhatWouldHappen_AndWritesNothing()
    {
        var w = OpenNovember(out var open);
        w.AddTx(open, "2026-11-27", 15m);
        var deposit = w.Paycheck(open, "2026-11-26", 3732.93m, MonicaCard);

        var outcome = await w.Trigger.TryApplyAsync(w.Profile.Id, deposit, CancellationToken.None, dryRun: true);

        Assert.Equal("would_close", outcome.Result);
        Assert.Equal(2, outcome.Moved);
        Assert.Single(w.Periods);
        Assert.Equal(open.Id, deposit.BudgetPeriodId);
        await w.Profiles.DidNotReceive().UpdatePeriodDatesAsync(Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CalendarBudget_IsNeverTouched()
    {
        var w = new World(mode: "calendar");
        var open = w.AddPeriod("2026-11-01", "2026-11-30", confirmed: true);
        var deposit = w.Paycheck(open, "2026-11-26", 3732.93m, MonicaCard);

        var outcome = await w.Trigger.TryApplyAsync(w.Profile.Id, deposit, CancellationToken.None);

        Assert.Equal("skipped_not_paydays", outcome.Result);
        Assert.Single(w.Periods);
    }

    [Fact]
    public async Task ConfirmedPeriod_IsNotClosedEarly()
    {
        var w = new World();
        var open = w.AddPeriod("2026-10-29", "2026-11-30", confirmed: true);
        var deposit = w.Paycheck(open, "2026-11-26", 3732.93m, MonicaCard);

        var outcome = await w.Trigger.TryApplyAsync(w.Profile.Id, deposit, CancellationToken.None);

        Assert.Equal("skipped_period_end_confirmed", outcome.Result);
    }

    [Fact]
    public async Task NonIncomeDeposit_IsIgnored()
    {
        var w = OpenNovember(out var open);
        var tx = w.AddTx(open, "2026-11-26", 3732.93m);

        var outcome = await w.Trigger.TryApplyAsync(w.Profile.Id, tx, CancellationToken.None);

        Assert.Equal("skipped_not_income", outcome.Result);
    }
    private static World TwoClosedPeriods(out BudgetPeriod earlier, out BudgetPeriod later)
    {
        var w = new World();
        earlier = w.AddPeriod("2026-07-30", "2026-08-29", confirmed: true);
        later = w.AddPeriod("2026-08-30", "2026-09-28", confirmed: true);
        return w;
    }

    [Fact]
    public async Task RealignBoundary_MovingEarlier_PullsLaterDatedRowsIntoTheNextPeriod_AndLosesNothing()
    {
        var w = TwoClosedPeriods(out var earlier, out var later);
        var staysEarlier = w.AddTx(earlier, "2026-08-14", 50m);
        var movesLater = w.AddTx(earlier, "2026-08-28", 70m);
        var alsoMoves = w.Paycheck(earlier, "2026-08-29", 4449m, MauricioCard);
        var pinned = w.AddTx(earlier, "2026-08-29", 9m, overridden: true);
        var count = w.Count; var sum = w.Sum;

        var outcome = await w.Trigger.RealignBoundaryAsync(earlier, later, new DateOnly(2026, 8, 28), dryRun: false, CancellationToken.None);

        Assert.Equal("realigned", outcome.Result);
        Assert.Equal(new DateOnly(2026, 8, 27), earlier.EndDate);
        Assert.Equal(new DateOnly(2026, 8, 28), later.StartDate);
        Assert.Equal(earlier.Id, staysEarlier.BudgetPeriodId);
        Assert.Equal(later.Id, movesLater.BudgetPeriodId);
        Assert.Equal(later.Id, alsoMoves.BudgetPeriodId);
        Assert.Equal(earlier.Id, pinned.BudgetPeriodId);
        Assert.Equal((2, 1), (outcome.Moved, outcome.KeptOverridden));
        Assert.Equal((count, sum), (w.Count, w.Sum));
    }

    [Fact]
    public async Task RealignBoundary_MovingLater_PushesEarlierDatedRowsBack_ButKeepsCarriedOverRowsWhereTheyWere()
    {
        var w = TwoClosedPeriods(out var earlier, out var later);
        var movesBack = w.AddTx(later, "2026-08-30", 25m);
        var carried = w.AddTx(later, "2026-08-30", 300m);
        carried.CarriedFromBudgetPeriodId = earlier.Id;
        var staysLater = w.AddTx(later, "2026-09-02", 12m);
        var count = w.Count; var sum = w.Sum;

        var outcome = await w.Trigger.RealignBoundaryAsync(earlier, later, new DateOnly(2026, 9, 1), dryRun: false, CancellationToken.None);

        Assert.Equal("realigned", outcome.Result);
        Assert.Equal(new DateOnly(2026, 8, 31), earlier.EndDate);
        Assert.Equal(new DateOnly(2026, 9, 1), later.StartDate);
        Assert.Equal(earlier.Id, movesBack.BudgetPeriodId);
        Assert.Equal(later.Id, carried.BudgetPeriodId);
        Assert.Equal(later.Id, staysLater.BudgetPeriodId);
        Assert.Equal((count, sum), (w.Count, w.Sum));
    }

    [Fact]
    public async Task RealignBoundary_DryRun_ChangesNothing_AndNonAdjacentPeriodsAreRefused()
    {
        var w = TwoClosedPeriods(out var earlier, out var later);
        var tx = w.AddTx(earlier, "2026-08-29", 70m);

        var dry = await w.Trigger.RealignBoundaryAsync(earlier, later, new DateOnly(2026, 8, 28), dryRun: true, CancellationToken.None);

        Assert.Equal(("would_realign", 1), (dry.Result, dry.Moved));
        Assert.Equal(earlier.Id, tx.BudgetPeriodId);
        Assert.Equal(new DateOnly(2026, 8, 29), earlier.EndDate);

        var gap = w.AddPeriod("2026-10-05", "2026-11-04", confirmed: true);
        var refused = await w.Trigger.RealignBoundaryAsync(earlier, gap, new DateOnly(2026, 10, 1), dryRun: false, CancellationToken.None);
        Assert.Equal("skipped_periods_not_adjacent", refused.Result);
    }
}
