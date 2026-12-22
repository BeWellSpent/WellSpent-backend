using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure.Persistence;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

[Collection(PostgresCollection.Name)]
public sealed class FixedExpenseRepositoryTests(PostgresFixture db)
{
    private readonly FixedExpenseRepository _repo = new(db.DataSource);
    private readonly TransactionRepository _transactions = new(db.DataSource);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private Task<FixedExpense> NewAsync(Guid profile, string name = "Rent", Action<FixedExpense>? tweak = null)
    {
        var fe = new FixedExpense { BudgetProfileId = profile, Name = name, PlannedAmount = 1000m, DayOfMonth = 5 };
        tweak?.Invoke(fe);
        return _repo.CreateAsync(fe, Ct);
    }

    private Task<Transaction> BillAsync(Guid period, Guid fixedExpense, bool paid = false, string date = "2026-08-05") =>
        _transactions.CreateTransactionAsync(new Transaction
        {
            Name = "Rent", Amount = 1000m, PlannedAmount = 1000m, BudgetPeriodId = period, FixedExpenseId = fixedExpense, IsPaid = paid,
            Date = DateOnly.Parse(date), TransactionTypeId = 1,
        }, Ct);

    [Fact]
    public async Task Create_AppliesDefaults_AndRoundTrips()
    {
        var profile = await db.SeedProfileAsync();
        var created = await NewAsync(profile, tweak: f => { f.AnchorDate = new DateOnly(2026, 8, 5); f.EndDate = new DateOnly(2027, 8, 5); f.TotalPayments = 12; f.FrequencyUnit = 2; f.DayOfWeek = 3; });

        Assert.NotEqual(Guid.Empty, created.Id);
        Assert.Equal(("spend", true, 1, (short)2, (short)3, 12), (created.Flow, created.IsActive, created.IntervalMonths, created.FrequencyUnit, created.DayOfWeek, created.TotalPayments));
        Assert.Equal(new DateOnly(2027, 8, 5), (await _repo.GetByIdAsync(created.Id, Ct)).EndDate);
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetByIdAsync(Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task Update_KeepsTheFlowWhenNoneIsGiven_AndIsScopedToTheProfile()
    {
        var profile = await db.SeedProfileAsync();
        var fe = await NewAsync(profile, tweak: f => f.Flow = TransactionFlow.Transfer);

        fe.Name = "Rent 2"; fe.PlannedAmount = 1200m; fe.Flow = null;
        var updated = await _repo.UpdateAsync(fe, Ct);
        Assert.Equal(("Rent 2", 1200m, TransactionFlow.Transfer), (updated.Name, updated.PlannedAmount, updated.Flow));

        fe.Flow = TransactionFlow.Payment;
        Assert.Equal(TransactionFlow.Payment, (await _repo.UpdateAsync(fe, Ct)).Flow);

        fe.BudgetProfileId = Guid.NewGuid();
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdateAsync(fe, Ct));
    }

    [Fact]
    public async Task List_OnlyActive_ByName_AndFocusedToAPersonsMethods()
    {
        var profile = await db.SeedProfileAsync();
        var person = await db.SeedPersonAsync(profile);
        var other = await db.SeedPersonAsync(profile);
        var mine = await _transactions.CreatePaymentMethodAsync(new PaymentMethod { Name = "Mine", BudgetPersonId = person, UserId = db.UserId }, Ct);
        var theirs = await _transactions.CreatePaymentMethodAsync(new PaymentMethod { Name = "Theirs", BudgetPersonId = other, UserId = db.UserId }, Ct);
        await NewAsync(profile, "B-mine", f => f.PaymentMethodId = mine.Id);
        await NewAsync(profile, "A-theirs", f => f.PaymentMethodId = theirs.Id);
        await NewAsync(profile, "C-none");
        var inactive = await NewAsync(profile, "D-off");
        await _repo.DeactivateAsync(inactive.Id, profile, Ct);

        Assert.Equal(["A-theirs", "B-mine", "C-none"], (await _repo.ListAsync(profile, Ct)).Select(f => f.Name));
        Assert.Equal(["B-mine", "C-none"], (await _repo.ListAsync(profile, Ct, person)).Select(f => f.Name));
    }

    [Fact]
    public async Task UpdateFromPayment_SetPaidOff_AndDeactivate()
    {
        var profile = await db.SeedProfileAsync();
        var fe = await NewAsync(profile);

        await _repo.UpdateFromPaymentAsync(fe.Id, 950m, 7, 4, new DateOnly(2026, 8, 7), Ct);
        await _repo.UpdateFromPaymentAsync(Guid.NewGuid(), 1m, 1, 1, null, Ct);
        var read = await _repo.GetByIdAsync(fe.Id, Ct);
        Assert.Equal((950m, 7, (short)4, new DateOnly(2026, 8, 7)), (read.PlannedAmount, read.DayOfMonth, read.DayOfWeek, read.AnchorDate!.Value));

        await _repo.SetPaidOffAsync(fe.Id, profile, new DateOnly(2026, 8, 20), Ct);
        var paidOff = await _repo.GetByIdAsync(fe.Id, Ct);
        Assert.Equal((false, new DateOnly(2026, 8, 20)), (paidOff.IsActive, paidOff.PaidOffDate!.Value));
    }

    [Fact]
    public async Task SumPaid_AndHasTransactionOnDate()
    {
        var profile = await db.SeedProfileAsync();
        var period = await db.SeedPeriodAsync(profile);
        var fe = await NewAsync(profile);
        await BillAsync(period, fe.Id, paid: true);
        await BillAsync(period, fe.Id, paid: false, date: "2026-08-20");

        Assert.Equal(1000m, await _repo.SumPaidAmountAsync(fe.Id, Ct));
        Assert.Equal(0m, await _repo.SumPaidAmountAsync(Guid.NewGuid(), Ct));
        Assert.True(await _repo.HasTransactionOnDateAsync(fe.Id, new DateOnly(2026, 8, 20), Ct));
        Assert.False(await _repo.HasTransactionOnDateAsync(fe.Id, new DateOnly(2026, 8, 21), Ct));
    }

    [Fact]
    public async Task CurrentPeriodOperations_NeverReachIntoAnEarlierPeriod()
    {
        var profile = await db.SeedProfileAsync();
        var older = await db.ScalarAsync<Guid>($"insert into budget_period (budget_profile_id, start_date, end_date) values ('{profile}', '2026-07-01', '2026-07-31') returning id");
        var current = await db.SeedPeriodAsync(profile);
        var fe = await NewAsync(profile);
        var oldBill = await BillAsync(older, fe.Id, date: "2026-07-05");
        var unpaid = await BillAsync(current, fe.Id);

        Assert.Equal(unpaid.Id, (await _repo.GetTransactionAsync(fe.Id, profile, Ct))!.Id);
        Assert.Equal([unpaid.Id], await _repo.ListUnpaidTransactionIdsAsync(fe.Id, profile, Ct));

        await _repo.UpdateTransactionFromFixedExpenseAsync(fe.Id, profile, "Rent v2", 1500m, null, null, new DateOnly(2026, 8, 9), Ct);
        var updated = await _transactions.GetTransactionAsync(unpaid.Id, Ct);
        Assert.Equal(("Rent v2", 1500m, 1500m, new DateOnly(2026, 8, 9)), (updated.Name, updated.PlannedAmount, updated.Amount, updated.Date!.Value));
        Assert.Equal("Rent", (await _transactions.GetTransactionAsync(oldBill.Id, Ct)).Name);

        await _repo.DeleteUnpaidTransactionsAsync(fe.Id, profile, Ct);
        await Assert.ThrowsAsync<NotFoundException>(() => _transactions.GetTransactionAsync(unpaid.Id, Ct));
        await _transactions.GetTransactionAsync(oldBill.Id, Ct);
    }

    [Fact]
    public async Task UpdateFromFixedExpense_TemplateFlowWins_OtherwiseASignFlipRe_Signs_AndPaidRowsKeepTheirAmount()
    {
        var profile = await db.SeedProfileAsync();
        var period = await db.SeedPeriodAsync(profile);
        var fe = await NewAsync(profile);
        var unpaid = await BillAsync(period, fe.Id);

        await _repo.UpdateTransactionFromFixedExpenseAsync(fe.Id, profile, "Rent", -30m, null, null, new DateOnly(2026, 8, 5), Ct);
        Assert.Equal(TransactionFlow.Refund, (await _transactions.GetTransactionAsync(unpaid.Id, Ct)).Flow);
        await _repo.UpdateTransactionFromFixedExpenseAsync(fe.Id, profile, "Rent", -30m, null, null, new DateOnly(2026, 8, 5), Ct, TransactionFlow.Transfer);
        Assert.Equal(TransactionFlow.Transfer, (await _transactions.GetTransactionAsync(unpaid.Id, Ct)).Flow);

        var fe2 = await NewAsync(profile, "Gym");
        var paid = await BillAsync(period, fe2.Id, paid: true);
        await _repo.UpdatePaidTransactionFromFixedExpenseAsync(fe2.Id, profile, "Gym Pro", null, null, Ct, TransactionFlow.Payment);
        var after = await _transactions.GetTransactionAsync(paid.Id, Ct);
        Assert.Equal(("Gym Pro", 1000m, TransactionFlow.Payment), (after.Name, after.Amount, after.Flow));
    }

    [Fact]
    public async Task OccurrenceLookups_PickTheClosestToTheTargetDate()
    {
        var profile = await db.SeedProfileAsync();
        var period = await db.SeedPeriodAsync(profile);
        var fe = await NewAsync(profile);
        var early = await BillAsync(period, fe.Id, date: "2026-08-02");
        var late = await BillAsync(period, fe.Id, date: "2026-08-28");
        var paid = await BillAsync(period, fe.Id, paid: true, date: "2026-08-27");

        Assert.Equal(late.Id, (await _repo.GetUnpaidTransactionInPeriodAsync(fe.Id, period, new DateOnly(2026, 8, 30), Ct))!.Id);
        Assert.Equal(early.Id, (await _repo.GetUnpaidTransactionInPeriodAsync(fe.Id, period, new DateOnly(2026, 8, 1), Ct))!.Id);
        Assert.Equal(paid.Id, (await _repo.GetTransactionInPeriodAsync(fe.Id, period, new DateOnly(2026, 8, 26), Ct))!.Id);
        Assert.Null(await _repo.GetUnpaidTransactionInPeriodAsync(Guid.NewGuid(), period, null, Ct));
    }
}
