using WellSpent.Application.ExpenseSummary;
using WellSpent.Application.Reports;
using WellSpent.Domain.Entities;
using Xunit;

namespace WellSpent.Application.Tests.ExpenseSummary;

public sealed class ExpenseSummaryCalculatorTests
{
    private static readonly Guid ProfileId = Guid.NewGuid();
    private static readonly Guid PeriodId = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 6, 15);

    private static ExpenseSummaryData Data(
        List<BudgetPerson>? people = null, List<ExpenseAllocation>? allocations = null,
        List<SavingsSource>? savingsSources = null, List<FixedExpense>? activeFixedExpenses = null,
        List<IncomeSource>? incomeSources = null, List<IncomeEntry>? incomeEntries = null,
        List<PaymentMethod>? paymentMethods = null, List<Transaction>? transactions = null,
        int? savingsCategoryId = null, List<Transaction>? incomeTransactions = null, List<Transaction>? allTransactions = null) =>
        new()
        {
            Period = new BudgetPeriod { Id = PeriodId, BudgetProfileId = ProfileId },
            People = people ?? [],
            Allocations = allocations ?? [],
            SavingsSources = savingsSources ?? [],
            ActiveFixedExpenses = activeFixedExpenses ?? [],
            IncomeSources = incomeSources ?? [],
            IncomeEntries = incomeEntries ?? [],
            PaymentMethods = paymentMethods ?? [],
            Transactions = transactions ?? [],
            AllTransactions = allTransactions ?? transactions ?? [],
            IncomeTransactions = incomeTransactions ?? [],
            SavingsCategoryId = savingsCategoryId,
            Now = Today,
        };

    private static Transaction Tx(
        int? categoryId = null, decimal amount = 0, decimal? plannedAmount = null, int transactionTypeId = 2,
        bool isPaid = false, Guid? paymentMethodId = null, Guid? fixedExpenseId = null, DateOnly? date = null, Guid? id = null) =>
        new()
        {
            Id = id ?? Guid.NewGuid(), CategoryId = categoryId, Amount = amount, PlannedAmount = plannedAmount ?? amount,
            TransactionTypeId = transactionTypeId, IsPaid = isPaid, PaymentMethodId = paymentMethodId,
            FixedExpenseId = fixedExpenseId, Date = date ?? Today,
        };

    [Fact]
    public void PlannedButUnspentCategory_VisibleInOverview()
    {
        const int catId = 10;
        var data = Data(
            allocations: [new ExpenseAllocation { CategoryId = catId, PlannedAmount = 50.00m }],
            incomeSources: [new IncomeSource { BudgetProfileId = ProfileId, Name = "Salary", DefaultAmount = 1000.00m }],
            incomeEntries: [new IncomeEntry { BudgetPeriodId = PeriodId, Amount = 1000.00m }]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        var cat = Assert.Single(resp.OverviewCategories);
        Assert.Equal(catId, cat.CategoryId);
        Assert.Equal(50.00m, cat.PlannedTotal.ToDecimal());
        Assert.Equal(0m, cat.ActualTotal!.Value.ToDecimal());
        Assert.False(cat.IsOver);
        Assert.Equal(50.00m, resp.TotalPlanned.ToDecimal());
        Assert.Equal(0m, resp.TotalActual.ToDecimal());
        Assert.Equal(950.00m, resp.RemainderPlanned.ToDecimal());
        Assert.Equal(1000.00m, resp.RemainderActual.ToDecimal());
    }

    [Fact]
    public void BasicPlanAndOverviewParity()
    {
        const int catId = 1;
        var pmId = Guid.NewGuid();
        var data = Data(
            allocations: [new ExpenseAllocation { CategoryId = catId, PlannedAmount = 100.00m }],
            incomeSources: [new IncomeSource { BudgetProfileId = ProfileId, Name = "Salary", DefaultAmount = 500.00m }],
            incomeEntries: [new IncomeEntry { BudgetPeriodId = PeriodId, Amount = 500.00m }],
            transactions: [Tx(catId, 60.00m, 60.00m, paymentMethodId: pmId, isPaid: true)]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(100.00m, resp.TotalCommitted.ToDecimal());
        Assert.Equal(100.00m, resp.TotalPlanned.ToDecimal());
        Assert.Equal(60.00m, resp.TotalActual.ToDecimal());
        Assert.Equal(400.00m, resp.RemainderPlan.ToDecimal());
        Assert.Equal(440.00m, resp.RemainderActual.ToDecimal());
        Assert.Equal(400.00m, resp.RemainderPlanned.ToDecimal());
        Assert.Equal(0m, resp.TotalOverBudget.ToDecimal());
        Assert.Equal(0m, resp.TotalUnplanned.ToDecimal());
        Assert.Equal(100.00m, Assert.Single(resp.PlanCategories).PlannedTotal.ToDecimal());
        Assert.Equal(100.00m, Assert.Single(resp.OverviewCategories).PlannedTotal.ToDecimal());
        Assert.Equal(60.00m, resp.OverviewCategories[0].ActualTotal!.Value.ToDecimal());
    }

    [Fact]
    public void FixedFallback_DueThisPeriod_CountsTowardCommitted()
    {
        const int catId = 2;
        // No allocation for this category — must fall back to the Fixed transaction's planned amount.
        var data = Data(transactions: [Tx(catId, 0m, 30.00m, transactionTypeId: 1, isPaid: false)]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(30.00m, Assert.Single(resp.PlanCategories).PlannedTotal.ToDecimal());
        Assert.Equal(30.00m, resp.TotalCommitted.ToDecimal());
        Assert.Equal(0m, resp.OverviewCategories[0].ActualTotal!.Value.ToDecimal());
    }

    [Fact]
    public void PlanRow_ManualOnly_ReportsAllocatedTotalAndNoFixed()
    {
        var data = Data(allocations: [new ExpenseAllocation { CategoryId = 1, PlannedAmount = 100.00m }]);

        var row = Assert.Single(new ExpenseSummaryCalculator(data).Response().PlanCategories);

        Assert.Equal(100.00m, row.AllocatedTotal!.Value.ToDecimal());
        Assert.Null(row.FixedDueTotal);
    }

    [Fact]
    public void PlanRow_FixedOnly_ReportsFixedDueTotalAndNoAllocation()
    {
        var data = Data(transactions: [Tx(2, 0m, 30.00m, transactionTypeId: 1, isPaid: false)]);

        var row = Assert.Single(new ExpenseSummaryCalculator(data).Response().PlanCategories);

        Assert.Equal(30.00m, row.FixedDueTotal!.Value.ToDecimal());
        Assert.Null(row.AllocatedTotal);
    }

    [Fact]
    public void PlanRow_ManualAndFixed_ReportsBothAndTheAllocationStillWins()
    {
        var data = Data(
            allocations: [new ExpenseAllocation { CategoryId = 1, PlannedAmount = 500.00m }],
            transactions: [Tx(1, 0m, 268.00m, transactionTypeId: 1, isPaid: false)]);

        var resp = new ExpenseSummaryCalculator(data).Response();
        var row = Assert.Single(resp.PlanCategories);

        Assert.Equal(500.00m, row.AllocatedTotal!.Value.ToDecimal());
        Assert.Equal(268.00m, row.FixedDueTotal!.Value.ToDecimal());
        Assert.Equal(500.00m, row.PlannedTotal.ToDecimal()); // unchanged rule: manual wins, they don't add
        Assert.Equal(500.00m, resp.TotalCommitted.ToDecimal());
    }

    [Fact]
    public void PlanRow_FixedLargerThanManual_ReportsBothWhileTheManualAmountStillWins()
    {
        var data = Data(
            allocations: [new ExpenseAllocation { CategoryId = 1, PlannedAmount = 200.00m }],
            transactions: [Tx(1, 0m, 250.00m, transactionTypeId: 1, isPaid: false)]);

        var row = Assert.Single(new ExpenseSummaryCalculator(data).Response().PlanCategories);

        Assert.Equal(200.00m, row.PlannedTotal.ToDecimal());
        Assert.Equal(200.00m, row.AllocatedTotal!.Value.ToDecimal());
        Assert.Equal(250.00m, row.FixedDueTotal!.Value.ToDecimal());
    }

    [Fact]
    public void OverviewRows_DoNotCarryTheSourceBreakdown()
    {
        var data = Data(
            allocations: [new ExpenseAllocation { CategoryId = 1, PlannedAmount = 500.00m }],
            transactions: [Tx(1, 0m, 268.00m, transactionTypeId: 1, isPaid: false)]);

        var row = Assert.Single(new ExpenseSummaryCalculator(data).Response().OverviewCategories);

        Assert.Null(row.AllocatedTotal);
        Assert.Null(row.FixedDueTotal);
    }

    [Fact]
    public void NotDueFixedTemplate_InformationalOnly()
    {
        const int catId = 3;
        var data = Data(activeFixedExpenses: [new FixedExpense { BudgetProfileId = ProfileId, Name = "Prime", CategoryId = catId, PlannedAmount = 20.00m, IsActive = true, CreatedAt = Today.ToDateTime(TimeOnly.MinValue) }]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        var row = Assert.Single(resp.PlanCategories);
        Assert.Equal(0m, row.PlannedTotal.ToDecimal());
        Assert.NotNull(row.NotDuePlannedTotal);
        Assert.Equal(20.00m, row.NotDuePlannedTotal!.Value.ToDecimal());
        Assert.NotNull(row.NextDueDate);
        Assert.Equal(0m, resp.TotalCommitted.ToDecimal());
        Assert.Equal(0m, resp.TotalPlanned.ToDecimal());
        Assert.Empty(resp.OverviewCategories);
    }

    [Fact]
    public void NotDueFixedTemplate_EarliestDueDateWins()
    {
        const int catId = 3;
        var created = Today.ToDateTime(TimeOnly.MinValue);
        var data = Data(activeFixedExpenses: [
            new FixedExpense { BudgetProfileId = ProfileId, Name = "A", CategoryId = catId, PlannedAmount = 20.00m, IsActive = true, DayOfMonth = 28, CreatedAt = created },
            new FixedExpense { BudgetProfileId = ProfileId, Name = "B", CategoryId = catId, PlannedAmount = 5.00m, IsActive = true, DayOfMonth = 2, CreatedAt = created },
        ]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        var row = Assert.Single(resp.PlanCategories);
        Assert.Equal(25.00m, row.NotDuePlannedTotal!.Value.ToDecimal());
        Assert.NotNull(row.NextDueDate);
        Assert.Equal(new DateOnly(Today.Year, Today.Month, 2), row.NextDueDate);
    }

    [Fact]
    public void PlanRowsSumToTotalCommitted()
    {
        const int allocCat = 1, dueCat = 2, notDueCat = 3;
        var methodId = Guid.NewGuid();
        var created = Today.ToDateTime(TimeOnly.MinValue);
        var data = Data(
            allocations: [new ExpenseAllocation { CategoryId = allocCat, PlannedAmount = 100.00m }],
            transactions: [Tx(dueCat, 0m, 30.00m, transactionTypeId: 1, paymentMethodId: methodId)],
            activeFixedExpenses: [new FixedExpense { BudgetProfileId = ProfileId, Name = "Upcoming", CategoryId = notDueCat, PlannedAmount = 20.00m, IsActive = true, CreatedAt = created }]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(3, resp.PlanCategories.Count);
        var sum = resp.PlanCategories.Sum(r => r.PlannedTotal.ToDecimal());
        Assert.Equal(130.00m, sum);
        Assert.Equal(sum, resp.TotalCommitted.ToDecimal());
    }

    [Fact]
    public void SavingsCategory_UsesSavingsSourceSum()
    {
        const int savingsCatId = 4;
        var data = Data(
            savingsCategoryId: savingsCatId,
            savingsSources: [new SavingsSource { BudgetProfileId = ProfileId, Name = "A", Amount = 200.00m }, new SavingsSource { BudgetProfileId = ProfileId, Name = "B", Amount = 50.00m }],
            // Deliberately also give the Savings category an allocation — it must be ignored.
            allocations: [new ExpenseAllocation { CategoryId = savingsCatId, PlannedAmount = 999.00m }]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(250.00m, Assert.Single(resp.PlanCategories).PlannedTotal.ToDecimal());
        // Savings is an allocation, not an expense (issue #94) — excluded from
        // totalCommitted, folded into totalCommittedIncludingSavings instead.
        Assert.Equal(0.00m, resp.TotalCommitted.ToDecimal());
        Assert.Equal(250.00m, resp.TotalCommittedIncludingSavings.ToDecimal());
        Assert.Equal(250.00m, resp.SavingsPlannedTotal.ToDecimal());
    }

    [Fact]
    public void SavingsCategory_ExcludedFromOverviewTotalsAndActualSplit()
    {
        const int savingsCatId = 4;
        const int expenseCatId = 5;
        var pmId = Guid.NewGuid();
        var data = Data(
            savingsCategoryId: savingsCatId,
            savingsSources: [new SavingsSource { BudgetProfileId = ProfileId, Name = "A", Amount = 200.00m }],
            allocations: [new ExpenseAllocation { CategoryId = expenseCatId, PlannedAmount = 100.00m }],
            paymentMethods: [new PaymentMethod { Id = pmId, Name = "Cash" }],
            transactions: [
                // A real savings transfer, categorized as Savings — must not count as spend.
                Tx(savingsCatId, 200.00m, 200.00m, isPaid: true, paymentMethodId: pmId),
                Tx(expenseCatId, 60.00m, 60.00m, isPaid: true, paymentMethodId: pmId),
            ]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(100.00m, resp.TotalPlanned.ToDecimal());
        Assert.Equal(60.00m, resp.TotalActual.ToDecimal());
        Assert.Equal(60.00m, resp.VariableActualTotal.ToDecimal());
        Assert.Equal(0.00m, resp.FixedActualTotal.ToDecimal());
        Assert.Equal(300.00m, resp.TotalPlannedIncludingSavings.ToDecimal());
        Assert.Equal(260.00m, resp.TotalActualIncludingSavings.ToDecimal());
        Assert.Equal(200.00m, resp.SavingsPlannedTotal.ToDecimal());
        Assert.Equal(200.00m, resp.SavingsActualTotal.ToDecimal());
    }

    [Fact]
    public void OverBudgetAndUnplanned()
    {
        const int plannedCat = 7;
        var data = Data(
            allocations: [new ExpenseAllocation { CategoryId = plannedCat, PlannedAmount = 50.00m }],
            transactions: [
                Tx(plannedCat, 80.00m, 80.00m, isPaid: true),
                Tx(null, 25.00m, 25.00m, isPaid: true),
            ]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        var cat = Assert.Single(resp.OverviewCategories);
        Assert.True(cat.IsOver);
        Assert.Equal(30.00m, resp.TotalOverBudget.ToDecimal());
        Assert.Equal(25.00m, resp.TotalUnplanned.ToDecimal());
        Assert.Equal(25.00m, resp.UncategorizedActual.ToDecimal());
        Assert.Equal(105.00m, resp.TotalActual.ToDecimal());
    }

    [Fact]
    public void PersonBreakdowns()
    {
        const int catId = 8;
        const int person1 = 1, person2 = 2;
        var data = Data(
            people: [new BudgetPerson { BudgetProfileId = ProfileId, Id = person1, Role = "admin" }, new BudgetPerson { BudgetProfileId = ProfileId, Id = person2, Role = "collaborator" }],
            allocations: [
                new ExpenseAllocation { CategoryId = catId, BudgetPersonId = person1, PlannedAmount = 30.00m },
                new ExpenseAllocation { CategoryId = catId, BudgetPersonId = person2, PlannedAmount = 70.00m },
            ]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        var breakdowns = Assert.Single(resp.PlanCategories).PersonBreakdowns;
        Assert.Equal(2, breakdowns.Count);
        Assert.Equal(30.00m, breakdowns.Single(b => b.BudgetPersonId == person1).PlannedTotal.ToDecimal());
        Assert.Equal(70.00m, breakdowns.Single(b => b.BudgetPersonId == person2).PlannedTotal.ToDecimal());
    }

    [Fact]
    public void People_OnePerActivePerson_WithSpendSavingsAndIncomeAgainstPlan()
    {
        const int groceries = 1, savingsCat = 99;
        const int me = 1, sam = 2;
        var myCard = Guid.NewGuid();
        var samCard = Guid.NewGuid();
        var data = Data(
            people: [new BudgetPerson { BudgetProfileId = ProfileId, Id = me, Role = "admin" }, new BudgetPerson { BudgetProfileId = ProfileId, Id = sam, Role = "collaborator" }],
            paymentMethods: [new PaymentMethod { Id = myCard, Name = "Mine", BudgetPersonId = me }, new PaymentMethod { Id = samCard, Name = "Sam's", BudgetPersonId = sam }],
            allocations: [new ExpenseAllocation { CategoryId = groceries, BudgetPersonId = me, PlannedAmount = 500.00m }],
            savingsSources: [new SavingsSource { BudgetProfileId = ProfileId, Name = "Fund", Amount = 200.00m, BudgetPersonId = me }],
            incomeSources: [
                new IncomeSource { BudgetProfileId = ProfileId, Name = "Mine", DefaultAmount = 3000.00m, BudgetPersonId = me },
                new IncomeSource { BudgetProfileId = ProfileId, Name = "Sam", DefaultAmount = 2000.00m, BudgetPersonId = sam },
            ],
            transactions: [
                Tx(groceries, 120.00m, paymentMethodId: myCard),
                Tx(savingsCat, 200.00m, paymentMethodId: myCard),
                Tx(null, 15.00m, paymentMethodId: myCard), // uncategorized still counts as spent
            ],
            incomeTransactions: [Tx(null, -3000.00m, paymentMethodId: myCard)],
            savingsCategoryId: savingsCat);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(2, resp.People.Count);
        var mine = resp.People.Single(p => p.BudgetPersonId == me);
        Assert.Equal(335.00m, mine.SpentActual.ToDecimal()); // 120 + 200 savings + 15 uncategorized
        Assert.Equal(700.00m, mine.SpentPlanned.ToDecimal()); // 500 allocation + 200 savings
        Assert.Equal(200.00m, mine.SavedActual.ToDecimal());
        Assert.Equal(200.00m, mine.SavedPlanned.ToDecimal());
        Assert.Equal(3000.00m, mine.IncomeActual.ToDecimal());
        Assert.Equal(3000.00m, mine.IncomePlanned.ToDecimal());

        var sams = resp.People.Single(p => p.BudgetPersonId == sam);
        Assert.Equal(0m, sams.SpentActual.ToDecimal()); // no activity still gets a card
        Assert.Equal(2000.00m, sams.IncomePlanned.ToDecimal());
        Assert.Equal(0m, sams.IncomeActual.ToDecimal());
    }

    [Fact]
    public void UnattributedSpent_CountsSpendWithNoPersonAndBelongsToNoOne()
    {
        const int dining = 3;
        const int me = 1;
        var personless = Guid.NewGuid();
        var data = Data(
            people: [new BudgetPerson { BudgetProfileId = ProfileId, Id = me, Role = "admin" }],
            paymentMethods: [new PaymentMethod { Id = personless, Name = "Shared card" }],
            transactions: [Tx(dining, 40.00m, paymentMethodId: personless), Tx(dining, 10.00m)]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(50.00m, resp.UnattributedSpent.ToDecimal());
        Assert.Equal(0m, Assert.Single(resp.People).SpentActual.ToDecimal());
    }

    [Fact]
    public void People_PlannedExpensesAndRemaining_ComeFromTheServer()
    {
        const int groceries = 1, savingsCat = 99, me = 1;
        var data = Data(
            people: [new BudgetPerson { BudgetProfileId = ProfileId, Id = me, Role = "admin" }],
            allocations: [new ExpenseAllocation { CategoryId = groceries, BudgetPersonId = me, PlannedAmount = 2500.00m }],
            savingsSources: [new SavingsSource { BudgetProfileId = ProfileId, Name = "Fund", Amount = 400.00m, BudgetPersonId = me }],
            incomeSources: [new IncomeSource { BudgetProfileId = ProfileId, Name = "Mine", DefaultAmount = 3400.00m, BudgetPersonId = me }],
            savingsCategoryId: savingsCat);

        var mine = Assert.Single(new ExpenseSummaryCalculator(data).Response().People);

        Assert.Equal(2900.00m, mine.SpentPlanned.ToDecimal());
        Assert.Equal(2500.00m, mine.PlannedExpenses.ToDecimal());
        Assert.Equal(500.00m, mine.PlannedRemaining.ToDecimal());
    }

    [Fact]
    public void People_ExpensesActual_IsSpendingWithoutSavings()
    {
        const int groceries = 1, savingsCat = 99, me = 1;
        var card = Guid.NewGuid();
        var data = Data(
            people: [new BudgetPerson { BudgetProfileId = ProfileId, Id = me, Role = "admin" }],
            paymentMethods: [new PaymentMethod { Id = card, Name = "Checking", BudgetPersonId = me }],
            transactions: [Tx(groceries, 500.00m, paymentMethodId: card), Tx(savingsCat, 150.00m, paymentMethodId: card)],
            savingsCategoryId: savingsCat);

        var mine = Assert.Single(new ExpenseSummaryCalculator(data).Response().People);

        Assert.Equal(650.00m, mine.SpentActual.ToDecimal());
        Assert.Equal(150.00m, mine.SavedActual.ToDecimal());
        Assert.Equal(500.00m, mine.ExpensesActual.ToDecimal());
    }

    [Fact]
    public void People_PlanUsedCappedFixedFirst_OverPlanUnplannedAndLeftAfterBills()
    {
        const int pet = 1, loan = 2, utilities = 3, eatingOut = 4, house = 5, savingsCat = 99, me = 1;
        var card = Guid.NewGuid();
        var data = Data(
            people: [new BudgetPerson { BudgetProfileId = ProfileId, Id = me, Role = "admin" }],
            paymentMethods: [new PaymentMethod { Id = card, Name = "Checking", BudgetPersonId = me }],
            allocations: [new ExpenseAllocation { CategoryId = eatingOut, BudgetPersonId = me, PlannedAmount = 300m }],
            savingsSources: [new SavingsSource { BudgetProfileId = ProfileId, Name = "Fund", Amount = 2850m, BudgetPersonId = me }],
            incomeSources: [new IncomeSource { BudgetProfileId = ProfileId, Name = "Salary", DefaultAmount = 4000m, BudgetPersonId = me }],
            transactions:
            [
                // Pet: the unpaid bill keeps its 204 reserved, so the vet bills are all over plan.
                Tx(pet, 204m, transactionTypeId: 1, paymentMethodId: card),
                Tx(pet, 803m, paymentMethodId: card),
                // Loan: plan 986, the paid 870 counts first, the unpaid 116 is reserved, the extra 436 is over.
                Tx(loan, 870m, transactionTypeId: 1, isPaid: true, paymentMethodId: card),
                Tx(loan, 116m, transactionTypeId: 1, paymentMethodId: card),
                Tx(loan, 436m, paymentMethodId: card),
                // Utilities: planned 245, paid 71 — counts the real 71, leaving 174 of plan unused.
                Tx(utilities, 71m, plannedAmount: 245m, transactionTypeId: 1, isPaid: true, paymentMethodId: card),
                Tx(eatingOut, 556m, paymentMethodId: card),
                Tx(house, 461m, paymentMethodId: card),
                Tx(null, 10m, paymentMethodId: card),
                Tx(savingsCat, 250m, paymentMethodId: card),
            ],
            savingsCategoryId: savingsCat);

        var mine = Assert.Single(new ExpenseSummaryCalculator(data).Response().People);

        Assert.Equal(1735m, mine.PlannedExpenses.ToDecimal());   // 204 + 986 + 245 + 300
        Assert.Equal(1241m, mine.PlannedSpent.ToDecimal());      // 0 + 870 + 71 + 300
        Assert.Equal(1495m, mine.OverPlan.ToDecimal());          // 803 + 436 + 256
        Assert.Equal(471m, mine.Unplanned.ToDecimal());          // house 461 + uncategorized 10
        Assert.Equal(mine.ExpensesActual.ToDecimal(), mine.PlannedSpent.ToDecimal() + mine.OverPlan.ToDecimal() + mine.Unplanned.ToDecimal());
        Assert.Equal(mine.OverPlan.ToDecimal() + mine.Unplanned.ToDecimal(), mine.OtherSpent.ToDecimal());
        Assert.Equal(320m, mine.FixedToPay.ToDecimal());         // 204 + 116
        Assert.Equal(223m, mine.LeftAfterBills.ToDecimal());     // 4000 - 3457 - 320; the 2600 of savings not yet made isn't counted
    }

    [Fact]
    public void People_LeftAfterBills_IgnoresSavingsNotYetMade()
    {
        const int savingsCat = 99, me = 1;
        var card = Guid.NewGuid();
        var data = Data(
            people: [new BudgetPerson { BudgetProfileId = ProfileId, Id = me, Role = "admin" }],
            paymentMethods: [new PaymentMethod { Id = card, Name = "Checking", BudgetPersonId = me }],
            savingsSources: [new SavingsSource { BudgetProfileId = ProfileId, Name = "Fund", Amount = 500m, BudgetPersonId = me }],
            incomeSources: [new IncomeSource { BudgetProfileId = ProfileId, Name = "Salary", DefaultAmount = 1000m, BudgetPersonId = me }],
            transactions: [Tx(savingsCat, 150m, paymentMethodId: card)],
            savingsCategoryId: savingsCat);

        var mine = Assert.Single(new ExpenseSummaryCalculator(data).Response().People);

        Assert.Equal(850m, mine.LeftAfterBills.ToDecimal()); // 1000 - 150 saved; the 350 still planned is not subtracted
    }

    [Fact]
    public void PlanCategory_ManualWinsPerOwner_CategorySumsOwners()
    {
        const int family = 1, groceries = 2, mauricio = 1, monica = 2;
        var hisCard = Guid.NewGuid();
        var herCard = Guid.NewGuid();
        var data = Data(
            people:
            [
                new BudgetPerson { BudgetProfileId = ProfileId, Id = mauricio, Role = "admin" },
                new BudgetPerson { BudgetProfileId = ProfileId, Id = monica, Role = "admin" },
            ],
            paymentMethods:
            [
                new PaymentMethod { Id = hisCard, Name = "His", BudgetPersonId = mauricio },
                new PaymentMethod { Id = herCard, Name = "Hers", BudgetPersonId = monica },
            ],
            allocations:
            [
                new ExpenseAllocation { CategoryId = family, BudgetPersonId = monica, PlannedAmount = 570m },
                new ExpenseAllocation { CategoryId = family, PlannedAmount = 300m }, // shared
                new ExpenseAllocation { CategoryId = groceries, BudgetPersonId = monica, PlannedAmount = 400m },
            ],
            transactions:
            [
                // His fixed bill is his plan; her manual amount doesn't cover it.
                Tx(family, 550m, transactionTypeId: 1, paymentMethodId: hisCard),
                // Her own fixed bill sits inside her own manual amount.
                Tx(groceries, 100m, transactionTypeId: 1, paymentMethodId: herCard),
            ]);

        var plan = new ExpenseSummaryCalculator(data).Response().PlanCategories;

        var familyRow = plan.Single(c => c.CategoryId == family);
        Assert.Equal(1420m, familyRow.PlannedTotal.ToDecimal());            // 550 + 570 + 300
        Assert.Equal(550m, familyRow.FixedOutsideManualTotal!.Value.ToDecimal());
        Assert.Equal(870m, familyRow.AllocatedTotal!.Value.ToDecimal());
        var groceriesRow = plan.Single(c => c.CategoryId == groceries);
        Assert.Equal(400m, groceriesRow.PlannedTotal.ToDecimal());
        Assert.Null(groceriesRow.FixedOutsideManualTotal);
    }

    [Fact]
    public void UnattributedPlanned_UsesManualOverFixedPerCategory_AndIncludesPersonlessSavings()
    {
        const int rent = 1, utilities = 2, savingsCat = 99, me = 1;
        var personless = Guid.NewGuid();
        var data = Data(
            people: [new BudgetPerson { BudgetProfileId = ProfileId, Id = me, Role = "admin" }],
            paymentMethods: [new PaymentMethod { Id = personless, Name = "Joint" }],
            // Rent: no allocation, a fixed bill on a personless card -> counts as fixed.
            // Utilities: a personless manual 250 beats a personless fixed 180 -> 250, never 430.
            allocations: [new ExpenseAllocation { CategoryId = utilities, PlannedAmount = 250.00m }],
            savingsSources: [new SavingsSource { BudgetProfileId = ProfileId, Name = "Joint fund", Amount = 100.00m }],
            transactions: [
                Tx(rent, 0m, 1850.00m, transactionTypeId: 1, paymentMethodId: personless),
                Tx(utilities, 0m, 180.00m, transactionTypeId: 1, paymentMethodId: personless),
            ],
            savingsCategoryId: savingsCat);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(2200.00m, resp.UnattributedPlanned.ToDecimal()); // 1850 + 250 + 100
    }

    [Fact]
    public void FixedDue_TotalAndTemplateIds_IncludeUncategorizedBills()
    {
        var rentTemplate = Guid.NewGuid();
        var mysteryTemplate = Guid.NewGuid();
        var data = Data(transactions: [
            Tx(1, 0m, 1850.00m, transactionTypeId: 1, fixedExpenseId: rentTemplate),
            Tx(null, 0m, 40.00m, transactionTypeId: 1, fixedExpenseId: mysteryTemplate),
            Tx(1, 60.00m), // variable, not a bill
        ]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(1890.00m, resp.FixedDuePlannedTotal.ToDecimal());
        Assert.Equal(new HashSet<Guid> { rentTemplate, mysteryTemplate }, resp.DueFixedExpenseIds.ToHashSet());
    }

    [Fact]
    public void ActualSplitByType_SumsToTotalActual()
    {
        const int catId = 7;
        var data = Data(transactions: [
            Tx(catId, 100.00m, transactionTypeId: 1, isPaid: true),
            // Unpaid Fixed: not spend yet, counts toward neither half.
            Tx(catId, 500.00m, transactionTypeId: 1, isPaid: false),
            Tx(catId, 30.00m, transactionTypeId: 2),
            Tx(null, 5.00m, transactionTypeId: 2),
        ]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(100.00m, resp.FixedActualTotal.ToDecimal());
        Assert.Equal(35.00m, resp.VariableActualTotal.ToDecimal());
        Assert.Equal(135.00m, resp.TotalActual.ToDecimal());
        Assert.Equal(resp.TotalActual.ToDecimal(), resp.FixedActualTotal.ToDecimal() + resp.VariableActualTotal.ToDecimal());
    }

    [Fact]
    public void OverBudgetIds_FlagFromCrossingPointOnward()
    {
        const int catId = 7;
        var under = Guid.NewGuid(); // running 40, plan 100 — under
        var crossing = Guid.NewGuid(); // running 110 — this one crosses
        var after = Guid.NewGuid(); // running 130 — already over

        var data = Data(
            allocations: [new ExpenseAllocation { CategoryId = catId, PlannedAmount = 100.00m }],
            // Deliberately out of chronological order: the walk has to sort.
            transactions: [
                Tx(catId, 20.00m, id: after, date: new DateOnly(2026, 6, 20)),
                Tx(catId, 40.00m, id: under, date: new DateOnly(2026, 6, 1)),
                Tx(catId, 70.00m, id: crossing, date: new DateOnly(2026, 6, 10)),
            ]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.DoesNotContain(under, resp.OverBudgetTransactionIds);
        Assert.Contains(crossing, resp.OverBudgetTransactionIds);
        Assert.Contains(after, resp.OverBudgetTransactionIds);
        Assert.Equal(2, resp.OverBudgetTransactionIds.Count);
    }

    [Fact]
    public void OverBudgetIds_IgnoreFixedAndReceived()
    {
        const int catId = 7;
        var data = Data(
            allocations: [new ExpenseAllocation { CategoryId = catId, PlannedAmount = 10.00m }],
            transactions: [
                // Paid Fixed well past the plan — never a filter candidate, the filter is about variable spending.
                Tx(catId, 900.00m, transactionTypeId: 1, isPaid: true, date: new DateOnly(2026, 6, 1)),
                // Money in cannot push a category over.
                Tx(catId, -50.00m, date: new DateOnly(2026, 6, 2)),
            ]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Empty(resp.OverBudgetTransactionIds);
    }

    [Fact]
    public void OverBudgetIds_UnplannedCategoryFlagsFromFirstSpend()
    {
        const int catId = 7;
        var first = Guid.NewGuid();
        var data = Data(transactions: [Tx(catId, 5.00m, id: first, date: new DateOnly(2026, 6, 1))]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal([first], resp.OverBudgetTransactionIds);
    }

    [Fact]
    public void NotDueTemplateSurvivesADueSiblingInTheSameCategory()
    {
        const int catId = 3;
        var dueTemplateId = Guid.NewGuid();
        var upcomingTemplateId = Guid.NewGuid();
        var created = Today.ToDateTime(TimeOnly.MinValue);

        var data = Data(
            // Netflix: spawned into this period from dueTemplateId.
            transactions: [Tx(catId, 15.00m, 15.00m, transactionTypeId: 1, isPaid: true, fixedExpenseId: dueTemplateId)],
            activeFixedExpenses: [
                new FixedExpense { Id = dueTemplateId, BudgetProfileId = ProfileId, Name = "Netflix", CategoryId = catId, PlannedAmount = 15.00m, IsActive = true, DayOfMonth = 10, CreatedAt = created },
                new FixedExpense { Id = upcomingTemplateId, BudgetProfileId = ProfileId, Name = "Prime", CategoryId = catId, PlannedAmount = 139.00m, IsActive = true, DayOfMonth = 20, CreatedAt = created },
            ]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        var row = Assert.Single(resp.PlanCategories);
        Assert.NotNull(row.NotDuePlannedTotal);
        // Only the upcoming template counts — the due one is already in PlannedTotal.
        Assert.Equal(139.00m, row.NotDuePlannedTotal!.Value.ToDecimal());
        // The due bill alone is the plan; an upcoming one is never a planned tier.
        Assert.Equal(15.00m, row.PlannedTotal.ToDecimal());
        Assert.NotNull(row.NextDueDate);
    }

    [Fact]
    public void ActualIncome_TotalAndPerPersonAttribution()
    {
        const int person1 = 1, person2 = 2;
        var pm1 = Guid.NewGuid();
        var pm2 = Guid.NewGuid();
        var data = Data(
            people: [new BudgetPerson { BudgetProfileId = ProfileId, Id = person1, Role = "admin" }, new BudgetPerson { BudgetProfileId = ProfileId, Id = person2, Role = "collaborator" }],
            paymentMethods: [new PaymentMethod { Id = pm1, Name = "Chase", BudgetPersonId = person1 }, new PaymentMethod { Id = pm2, Name = "Amex", BudgetPersonId = person2 }],
            incomeTransactions: [
                Tx(amount: -1000.00m, paymentMethodId: pm1),
                Tx(amount: -500.00m, paymentMethodId: pm2),
                // Unattributed: no payment method — counts in the total, not in any person's line.
                Tx(amount: -50.00m),
            ]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(1550.00m, resp.ActualIncomeTotal.ToDecimal());
        Assert.Equal(2, resp.ActualIncomeByPerson.Count);
        Assert.Equal(1000.00m, resp.ActualIncomeByPerson.Single(p => p.BudgetPersonId == person1).ActualIncome.ToDecimal());
        Assert.Equal(500.00m, resp.ActualIncomeByPerson.Single(p => p.BudgetPersonId == person2).ActualIncome.ToDecimal());
    }

    [Fact]
    public void ActualIncome_UnattributedPaymentMethodCountsInTotalOnly()
    {
        var pmNoPerson = Guid.NewGuid();
        var data = Data(
            paymentMethods: [new PaymentMethod { Id = pmNoPerson, Name = "Cash" }],
            incomeTransactions: [Tx(amount: -300.00m, paymentMethodId: pmNoPerson)]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(300.00m, resp.ActualIncomeTotal.ToDecimal());
        Assert.Empty(resp.ActualIncomeByPerson);
    }

    [Fact]
    public void ActualIncome_RemainderComputedAgainstTotalActual()
    {
        const int catId = 9;
        var data = Data(
            allocations: [new ExpenseAllocation { CategoryId = catId, PlannedAmount = 100.00m }],
            transactions: [Tx(catId, 60.00m, 60.00m, isPaid: true)],
            incomeTransactions: [Tx(amount: -500.00m)]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(500.00m, resp.ActualIncomeTotal.ToDecimal());
        Assert.Equal(60.00m, resp.TotalActual.ToDecimal());
        Assert.Equal(440.00m, resp.RemainderActualIncome.ToDecimal());
    }

    [Fact]
    public void ActualIncome_RemainderAlsoSubtractsRealSavings()
    {
        const int catId = 9, savingsCatId = 20;
        var data = Data(
            allocations: [new ExpenseAllocation { CategoryId = catId, PlannedAmount = 100.00m }],
            transactions: [Tx(catId, 60.00m, 60.00m, isPaid: true), Tx(savingsCatId, 150.00m, 150.00m, isPaid: true)],
            savingsCategoryId: savingsCatId,
            incomeTransactions: [Tx(amount: -500.00m)]);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(60.00m, resp.TotalActual.ToDecimal());
        Assert.Equal(210.00m, resp.TotalActualIncludingSavings.ToDecimal());
        Assert.Equal(290.00m, resp.RemainderActualIncome.ToDecimal());
    }

    [Fact]
    public void RemainderPlanIncludingSavings_SubtractsPlannedSavingsToo()
    {
        const int catId = 9, savingsCatId = 20;
        var data = Data(
            incomeSources: [new IncomeSource { Id = 1, Name = "Pay", DefaultAmount = 1000.00m, PaymentFrequency = "monthly", Recurring = true }],
            allocations: [new ExpenseAllocation { CategoryId = catId, PlannedAmount = 400.00m }],
            savingsSources: [new SavingsSource { Name = "Save", Amount = 150.00m }],
            savingsCategoryId: savingsCatId);

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(600.00m, resp.RemainderPlan.ToDecimal());
        Assert.Equal(450.00m, resp.RemainderPlanIncludingSavings.ToDecimal());
    }

    [Fact]
    public void ActualIncome_NoIncomeTransactions_ZeroTotalAndEmptyList()
    {
        var data = Data();

        var resp = new ExpenseSummaryCalculator(data).Response();

        Assert.Equal(0m, resp.ActualIncomeTotal.ToDecimal());
        Assert.Equal(0m, resp.RemainderActualIncome.ToDecimal());
        Assert.NotNull(resp.ActualIncomeByPerson);
        Assert.Empty(resp.ActualIncomeByPerson);
    }
    // ── Cards charged vs paid ────────────────────────────────────────────────

    private static Transaction Flow(decimal amount, string flow, Guid paymentMethodId) =>
        new() { Id = Guid.NewGuid(), Amount = amount, PlannedAmount = amount, Flow = flow, TransactionTypeId = 2, PaymentMethodId = paymentMethodId, Date = Today };

    [Fact]
    public void PersonCards_ChargedIsTheCountedSpendOnTheirCredit_AndPaidCountsEachPaymentOnce()
    {
        const int me = 1;
        var card = Guid.NewGuid();
        var checking = Guid.NewGuid();
        List<Transaction> all =
        [
            Flow(100m, TransactionFlow.Spend, card), Flow(-20m, TransactionFlow.Refund, card), Flow(50m, TransactionFlow.Spend, checking),
            Flow(300m, TransactionFlow.Payment, checking), Flow(-300m, TransactionFlow.Payment, card),
        ];
        var spendOnly = all.Where(t => t.Flow != TransactionFlow.Payment).ToList();
        var data = Data(
            people: [new BudgetPerson { Id = me, UserName = "Me", Role = "admin" }],
            paymentMethods:
            [
                new PaymentMethod { Name = "pm", Id = card, BudgetPersonId = me, PaymentTypeId = FlowTotals.CreditPaymentTypeId },
                new PaymentMethod { Name = "pm", Id = checking, BudgetPersonId = me, PaymentTypeId = 3 },
            ],
            transactions: spendOnly, allTransactions: all);

        var person = Assert.Single(new ExpenseSummaryCalculator(data).Response().People);

        Assert.Equal(80m, person.CardsCharged!.Value.ToDecimal());
        Assert.Equal(300m, person.CardsPaid!.Value.ToDecimal());
        Assert.Equal(-220m, person.CardsOwedChange!.Value.ToDecimal()); // 80 charged, 300 paid: the amount owed went down
        Assert.Equal(130m, person.SpentActual.ToDecimal()); // the card line is informational: Spent is unchanged
    }

    [Fact]
    public void PersonCards_AreAbsentForSomeoneWithoutACreditCard()
    {
        const int me = 1;
        var checking = Guid.NewGuid();
        var data = Data(
            people: [new BudgetPerson { Id = me, UserName = "Me", Role = "admin" }],
            paymentMethods: [new PaymentMethod { Name = "pm", Id = checking, BudgetPersonId = me, PaymentTypeId = 3 }],
            transactions: [Flow(50m, TransactionFlow.Spend, checking)]);

        var person = Assert.Single(new ExpenseSummaryCalculator(data).Response().People);

        Assert.Null(person.CardsCharged);
        Assert.Null(person.CardsPaid);
        Assert.Null(person.CardsOwedChange);
    }

    [Fact]
    public void PersonCards_ExcludedAndOtherPeoplesRowsDoNotCount()
    {
        const int me = 1, sam = 2;
        var mine = Guid.NewGuid();
        var theirs = Guid.NewGuid();
        var excluded = Flow(40m, TransactionFlow.Spend, mine);
        excluded.IsExcluded = true;
        var all = new List<Transaction> { Flow(25m, TransactionFlow.Spend, mine), excluded, Flow(999m, TransactionFlow.Spend, theirs) };
        var data = Data(
            people: [new BudgetPerson { Id = me, UserName = "Me", Role = "admin" }, new BudgetPerson { Id = sam, UserName = "Sam", Role = "admin" }],
            paymentMethods:
            [
                new PaymentMethod { Name = "pm", Id = mine, BudgetPersonId = me, PaymentTypeId = FlowTotals.CreditPaymentTypeId },
                new PaymentMethod { Name = "pm", Id = theirs, BudgetPersonId = sam, PaymentTypeId = FlowTotals.CreditPaymentTypeId },
            ],
            transactions: all.Where(t => !t.IsExcluded).ToList(), allTransactions: all);

        var people = new ExpenseSummaryCalculator(data).Response().People;

        Assert.Equal(25m, people.Single(p => p.BudgetPersonId == me).CardsCharged!.Value.ToDecimal());
        Assert.Equal(999m, people.Single(p => p.BudgetPersonId == sam).CardsCharged!.Value.ToDecimal());
    }
}
