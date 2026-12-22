using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure.Persistence;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

[Collection(PostgresCollection.Name)]
public sealed class TransactionRepositoryTests(PostgresFixture db)
{
    private readonly TransactionRepository _repo = new(db.DataSource);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private async Task<(Guid Profile, Guid Period)> NewPeriodAsync()
    {
        var profile = await db.SeedProfileAsync();
        return (profile, await db.SeedPeriodAsync(profile));
    }

    private Task<Transaction> AddAsync(Guid period, decimal amount, string? flow = null, Action<Transaction>? tweak = null)
    {
        var tx = new Transaction { Name = "Tx", Amount = amount, PlannedAmount = amount, BudgetPeriodId = period, Date = new DateOnly(2026, 8, 10), Flow = flow };
        tweak?.Invoke(tx);
        return _repo.CreateTransactionAsync(tx, Ct);
    }

    // ── flow derivation (#119) ──

    [Theory]
    [InlineData(80, TransactionFlow.Spend)]
    [InlineData(-20, TransactionFlow.Refund)]
    public async Task Create_WithoutAFlow_FollowsTheSign(int amount, string expected)
    {
        var (_, period) = await NewPeriodAsync();
        Assert.Equal(expected, (await AddAsync(period, amount)).Flow);
    }

    [Fact]
    public async Task Create_RoundTripsEveryField_AndKeepsAnExplicitFlowAndId()
    {
        var (_, period) = await NewPeriodAsync();
        var id = Guid.NewGuid();
        var created = await AddAsync(period, 500m, TransactionFlow.Payment, t =>
        {
            t.Id = id; t.RenewalDate = new DateOnly(2026, 9, 1); t.TransactionFrequencyId = 1; t.TransactionTypeId = 2; t.IsPaid = true;
            t.PaidDate = new DateOnly(2026, 8, 11); t.PlaidTransactionId = $"p-{id:N}"; t.PlaidPfcPrimary = "RENT"; t.PlaidPfcDetailed = "RENT.A";
            t.PlaidReferenceNumber = "ref"; t.PlaidPpdId = "ppd"; t.PeriodOverridden = true;
        });

        Assert.Equal(id, created.Id);
        Assert.Equal(TransactionFlow.Payment, created.Flow);
        var read = await _repo.GetTransactionAsync(id, Ct);
        Assert.Equal((new DateOnly(2026, 8, 10), new DateOnly(2026, 9, 1), new DateOnly(2026, 8, 11)), (read.Date, read.RenewalDate, read.PaidDate));
        Assert.Equal(("RENT", "RENT.A", "ref", "ppd", true, true), (read.PlaidPfcPrimary, read.PlaidPfcDetailed, read.PlaidReferenceNumber, read.PlaidPpdId, read.IsPaid, read.PeriodOverridden));
        Assert.Equal(500m, read.Amount);
    }

    [Fact]
    public async Task Create_WithoutAnId_GetsOneFromTheDatabase()
    {
        var (_, period) = await NewPeriodAsync();
        Assert.NotEqual(Guid.Empty, (await AddAsync(period, 5m)).Id);
    }

    [Fact]
    public async Task Update_CategoryChangeNeverChangesTheFlow_ButASignFlipMovesSpendToRefundNotIncome()
    {
        var (_, period) = await NewPeriodAsync();
        var venmo = await AddAsync(period, -12m, TransactionFlow.Transfer);
        var spend = await AddAsync(period, 30m);
        var income = await AddAsync(period, -3000m, TransactionFlow.Income);
        var category = await db.AnyCategoryAsync();

        venmo.CategoryId = category;
        Assert.Equal(TransactionFlow.Transfer, (await _repo.UpdateTransactionAsync(venmo, Ct)).Flow);

        spend.Amount = -30m;
        spend.Flow = null; // an explicit flow is kept, so the caller leaves it unset to let the sign decide
        income.Amount = 3000m;
        income.Flow = null;
        Assert.Equal(TransactionFlow.Refund, (await _repo.UpdateTransactionAsync(spend, Ct)).Flow);
        Assert.Equal(TransactionFlow.Income, (await _repo.UpdateTransactionAsync(income, Ct)).Flow);
    }

    [Fact]
    public async Task Update_ExplicitFlowIsKept_EvenWhenTheAmountChanges()
    {
        var (_, period) = await NewPeriodAsync();
        var tx = await AddAsync(period, 30m);
        tx.Flow = TransactionFlow.Transfer;
        tx.Amount = -30m;
        Assert.Equal(TransactionFlow.Transfer, (await _repo.UpdateTransactionAsync(tx, Ct)).Flow);
    }

    [Fact]
    public async Task Update_Missing_ThrowsNotFound() =>
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdateTransactionAsync(new Transaction { Id = Guid.NewGuid(), Name = "x" }, Ct));

    // ── paid / excluded / installment / period ──

    [Fact]
    public async Task MarkPaid_ThenUnmark_RestoresThePlannedAmount()
    {
        var (_, period) = await NewPeriodAsync();
        var bill = await AddAsync(period, 100m, tweak: t => t.PlannedAmount = 100m);

        var paid = await _repo.MarkTransactionAsPaidAsync(bill.Id, period, 87.5m, new DateOnly(2026, 8, 12), Ct);
        Assert.Equal((true, 87.5m, new DateOnly(2026, 8, 12)), (paid.IsPaid, paid.Amount, paid.PaidDate));

        var unpaid = await _repo.UnmarkTransactionAsPaidAsync(bill.Id, period, Ct);
        Assert.Equal((false, 100m, (DateOnly?)null), (unpaid.IsPaid, unpaid.Amount, unpaid.PaidDate));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.MarkTransactionAsPaidAsync(bill.Id, Guid.NewGuid(), 1m, new DateOnly(2026, 8, 12), Ct));
    }

    [Fact]
    public async Task Excluded_Installment_AndPeriodOverride_AreSetAndCleared()
    {
        var (profile, period) = await NewPeriodAsync();
        var other = await db.SeedPeriodAsync(profile);
        var fixedExpense = await db.ScalarAsync<Guid>($"insert into fixed_expense (budget_profile_id, name, planned_amount, day_of_month) values ('{profile}', 'Plan', 10, 1) returning id");
        var tx = await AddAsync(period, 50m);

        Assert.True((await _repo.SetTransactionExcludedAsync(tx.Id, period, true, Ct)).IsExcluded);
        var planned = await _repo.SetInstallmentPlanAsync(tx.Id, period, fixedExpense, Ct);
        Assert.Equal((true, fixedExpense), (planned.IsExcluded, planned.InstallmentFixedExpenseId!.Value));
        var cleared = await _repo.ClearInstallmentPlanAsync(tx.Id, period, Ct);
        Assert.Equal((false, (Guid?)null), (cleared.IsExcluded, cleared.InstallmentFixedExpenseId));

        var moved = await _repo.SetTransactionPeriodOverrideAsync(tx.Id, period, other, Ct);
        Assert.Equal((other, true), (moved.BudgetPeriodId!.Value, moved.PeriodOverridden));
        await _repo.ReassignPeriodAsync(tx.Id, period, Ct);
        Assert.Equal(period, (await _repo.GetTransactionAsync(tx.Id, Ct)).BudgetPeriodId);

        await _repo.SetFixedExpensePaidOffEarlyAsync(tx.Id, Ct);
        Assert.True((await _repo.GetTransactionAsync(tx.Id, Ct)).FixedExpensePaidOffEarly);
        await _repo.SetFlowAsync(tx.Id, TransactionFlow.OwnTransfer, Ct);
        Assert.Equal(TransactionFlow.OwnTransfer, (await _repo.GetTransactionAsync(tx.Id, Ct)).Flow);
    }

    [Fact]
    public async Task PeriodOverride_OnlyMovesATransactionThatIsInTheNamedSourcePeriod()
    {
        var (_, victimPeriod) = await NewPeriodAsync();
        var (_, attackerPeriod) = await NewPeriodAsync();
        var (_, attackerOther) = await NewPeriodAsync();
        var victimTx = await AddAsync(victimPeriod, 75m);

        // The caller names their own period as the source, but the transaction lives in someone else's budget.
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.SetTransactionPeriodOverrideAsync(victimTx.Id, attackerPeriod, attackerOther, Ct));

        var after = await _repo.GetTransactionAsync(victimTx.Id, Ct);
        Assert.Equal((victimPeriod, false), (after.BudgetPeriodId!.Value, after.PeriodOverridden));
    }

    [Fact]
    public async Task Delete_IsScopedToThePeriod_AndMatchesANullPeriodLikeEfDid()
    {
        var (_, period) = await NewPeriodAsync();
        var tx = await AddAsync(period, 5m);
        var orphan = await AddAsync(period, 6m, tweak: t => t.BudgetPeriodId = null);

        await _repo.DeleteTransactionAsync(tx.Id, Guid.NewGuid(), Ct);
        await _repo.GetTransactionAsync(tx.Id, Ct);
        await _repo.DeleteTransactionAsync(tx.Id, period, Ct);
        await _repo.DeleteTransactionAsync(orphan.Id, null, Ct);

        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetTransactionAsync(tx.Id, Ct));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetTransactionAsync(orphan.Id, Ct));
    }

    // ── listings ──

    [Fact]
    public async Task List_FiltersByCategoryTypeAndFocusedPerson_NewestFirst()
    {
        var (profile, period) = await NewPeriodAsync();
        var person = await db.SeedPersonAsync(profile);
        var otherPerson = await db.SeedPersonAsync(profile);
        var category = await db.AnyCategoryAsync();
        var mine = await _repo.CreatePaymentMethodAsync(new PaymentMethod { Name = "Mine", BudgetPersonId = person, UserId = db.UserId }, Ct);
        var theirs = await _repo.CreatePaymentMethodAsync(new PaymentMethod { Name = "Theirs", BudgetPersonId = otherPerson, UserId = db.UserId }, Ct);
        var a = await AddAsync(period, 1m, tweak: t => { t.PaymentMethodId = mine.Id; t.CategoryId = category; t.TransactionTypeId = 1; t.Date = new DateOnly(2026, 8, 1); });
        var b = await AddAsync(period, 2m, tweak: t => { t.PaymentMethodId = theirs.Id; t.Date = new DateOnly(2026, 8, 20); });
        var c = await AddAsync(period, 3m, tweak: t => t.Date = new DateOnly(2026, 8, 10));

        Assert.Equal([b.Id, c.Id, a.Id], (await _repo.ListTransactionsAsync(period, null, null, null, Ct)).Select(t => t.Id));
        Assert.Equal([a.Id], (await _repo.ListTransactionsAsync(period, category, null, null, Ct)).Select(t => t.Id));
        Assert.Equal([a.Id], (await _repo.ListTransactionsAsync(period, null, 1, null, Ct)).Select(t => t.Id));
        Assert.Equal([c.Id, a.Id], (await _repo.ListTransactionsAsync(period, null, null, person, Ct)).Select(t => t.Id));
    }

    [Fact]
    public async Task TransferCandidates_Mismatches_PlaidKeys_AndBalanceRows()
    {
        var (profile, period) = await NewPeriodAsync();
        var person = await db.SeedPersonAsync(profile);
        var method = await _repo.CreatePaymentMethodAsync(new PaymentMethod { Name = "Card", BudgetPersonId = person, UserId = db.UserId }, Ct);
        var transfer = await AddAsync(period, -50m, TransactionFlow.Transfer);
        await AddAsync(period, -50m, TransactionFlow.Transfer, t => t.IsExcluded = true);
        var plaid = await AddAsync(period, 9m, tweak: t => { t.PaymentMethodId = method.Id; t.PlaidTransactionId = $"p-{Guid.NewGuid():N}"; t.Name = null; });
        var outside = await AddAsync(period, 4m, tweak: t => t.Date = new DateOnly(2026, 10, 1));

        var candidates = await _repo.ListTransferCandidatesAsync(profile, -50m, new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 31), Ct);
        Assert.Equal([transfer.Id], candidates.Select(t => t.Id));

        var mismatched = await _repo.ListMismatchedPeriodAssignmentsAsync(Ct);
        Assert.Contains(mismatched, r => r.TransactionId == outside.Id && r.BudgetProfileId == profile && r.CurrentBudgetPeriodId == period);
        Assert.DoesNotContain(mismatched, r => r.TransactionId == transfer.Id);

        var key = Assert.Single(await _repo.ListPlaidRowKeysAsync(method.Id, Ct));
        Assert.Equal((plaid.PlaidTransactionId, 9m, ""), (key.PlaidTransactionId, key.Amount, key.Name));
        Assert.Single(await _repo.ListBalanceRowsAsync([method.Id], new DateOnly(2026, 8, 1), Ct));
        Assert.Empty(await _repo.ListBalanceRowsAsync([method.Id], new DateOnly(2026, 9, 1), Ct));
    }

    // ── plaid ──

    [Fact]
    public async Task Plaid_LookupUpdateRepointAndDelete()
    {
        var (_, period) = await NewPeriodAsync();
        var user = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(user);
        var item = await new PlaidItemRepository(db.DataSource).CreateAsync(new PlaidItem { UserId = user, BudgetProfileId = profile, AccessToken = "t", ItemId = $"i-{Guid.NewGuid():N}" }, Ct);
        var oldId = $"old-{Guid.NewGuid():N}";
        var newId = $"new-{Guid.NewGuid():N}";
        var tx = await AddAsync(period, 20m, tweak: t => { t.PlaidTransactionId = oldId; t.PlaidItemId = item.Id; });

        Assert.True(await _repo.ExistsTransactionByPlaidIdAsync(oldId, Ct));
        Assert.Equal(tx.Id, (await _repo.GetTransactionByPlaidIdAsync(oldId, Ct))!.Id);
        Assert.Null(await _repo.GetTransactionByPlaidIdAsync("nope", Ct));

        await _repo.UpdateTransactionFromPlaidAsync(oldId, "Renamed", -5m, Ct);
        var updated = await _repo.GetTransactionAsync(tx.Id, Ct);
        Assert.Equal(("Renamed", -5m, TransactionFlow.Refund), (updated.Name, updated.Amount, updated.Flow));

        var repointed = await _repo.RepointTransactionPlaidIdAsync(oldId, newId, "Posted", 21m, new DateOnly(2026, 8, 12), null, Ct);
        Assert.Equal((newId, item.Id, new DateOnly(2026, 8, 12), 21m), (repointed.PlaidTransactionId, repointed.PlaidItemId!.Value, repointed.Date!.Value, repointed.Amount));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.RepointTransactionPlaidIdAsync("missing", "x", "n", 1m, new DateOnly(2026, 8, 1), null, Ct));

        await _repo.DeleteTransactionByPlaidIdAsync(newId, Ct);
        Assert.False(await _repo.ExistsTransactionByPlaidIdAsync(newId, Ct));
    }

    [Fact]
    public async Task RestoreExcludedImports_OnlyUnexcludesImportsConfirmedAgainstTheGivenBills()
    {
        var (_, period) = await NewPeriodAsync();
        var bill = await AddAsync(period, 10m);
        var otherBill = await AddAsync(period, 10m);
        var matched = await AddAsync(period, 10m, tweak: t => t.IsExcluded = true);
        var unrelated = await AddAsync(period, 10m, tweak: t => t.IsExcluded = true);
        var reviews = new TransactionReviewRepository(db.DataSource);
        var review = await reviews.UpsertAsync(period, matched.Id, bill.Id, 90m, Ct);
        await reviews.UpdateStatusAsync(review.Id, "confirmed", Ct);
        var other = await reviews.UpsertAsync(period, unrelated.Id, otherBill.Id, 90m, Ct);
        await reviews.UpdateStatusAsync(other.Id, "confirmed", Ct);

        Assert.Equal(0, await _repo.RestoreExcludedImportsMatchedToAsync([], Ct));
        Assert.Equal(1, await _repo.RestoreExcludedImportsMatchedToAsync([bill.Id], Ct));
        Assert.False((await _repo.GetTransactionAsync(matched.Id, Ct)).IsExcluded);
        Assert.True((await _repo.GetTransactionAsync(unrelated.Id, Ct)).IsExcluded);
    }

    [Fact]
    public async Task ByFixedExpense_ListAndDelete()
    {
        var (profile, period) = await NewPeriodAsync();
        var fixedExpense = await db.ScalarAsync<Guid>($"insert into fixed_expense (budget_profile_id, name, planned_amount, day_of_month) values ('{profile}', 'Rent', 10, 1) returning id");
        await AddAsync(period, 10m, tweak: t => t.FixedExpenseId = fixedExpense);
        await AddAsync(period, 10m, tweak: t => t.FixedExpenseId = fixedExpense);

        Assert.Equal(2, (await _repo.ListByFixedExpenseAsync(fixedExpense, Ct)).Count);
        await _repo.DeleteByFixedExpenseAsync(fixedExpense, Ct);
        Assert.Empty(await _repo.ListByFixedExpenseAsync(fixedExpense, Ct));
    }

    // ── categories ──

    [Fact]
    public async Task Categories_ListHidesRetiredAndInactive_AndCrudIsOwnerScoped()
    {
        var user = await db.SeedUserAsync();
        var created = await _repo.CreateCategoryAsync("Coffee", user, "#fff", Ct);
        var old = await _repo.CreateCategoryAsync("Old", user, "#000", Ct);
        Assert.Equal(("Coffee", user, false, true), (created.Name, created.UserId!.Value, created.IsSystem, created.IsActive));
        Assert.NotNull(created.TypeId);

        var renamed = await _repo.UpdateCategoryAsync(created.Id, user, "Espresso", "#111", Ct);
        Assert.Equal(("Espresso", "#111"), (renamed.Name, renamed.Color));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdateCategoryAsync(created.Id, Guid.NewGuid(), "x", "#1", Ct));

        await _repo.DeleteCategoryAndReassignAsync(old.Id, user, created.Id, Ct);
        var listed = await _repo.ListCategoriesAsync(user, Ct);
        Assert.Contains(listed, c => c.Id == created.Id);
        Assert.DoesNotContain(listed, c => c.Id == old.Id);
        Assert.DoesNotContain(listed, c => c.SystemKey is "income" or "payment" or "transfer");
        Assert.Equal(created.Id, (await _repo.GetCategoryAsync(created.Id, Ct)).Id);
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetCategoryAsync(-1, Ct));
    }

    [Fact]
    public async Task Categories_DeleteReassignsTransactionsAndBills_AndForBudgetIncludesUsedHiddenOnes()
    {
        var user = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(user);
        var period = await db.SeedPeriodAsync(profile);
        var keep = await _repo.CreateCategoryAsync("Keep", user, "#1", Ct);
        var drop = await _repo.CreateCategoryAsync("Drop", user, "#2", Ct);
        var tx = await AddAsync(period, 5m, tweak: t => t.CategoryId = drop.Id);

        await _repo.DeleteCategoryAndReassignAsync(drop.Id, user, keep.Id, Ct);

        Assert.Equal(keep.Id, (await _repo.GetTransactionAsync(tx.Id, Ct)).CategoryId);
        Assert.Contains(await _repo.ListCategoriesForBudgetAsync(user, profile, Ct), c => c.Id == keep.Id);
        // A category already used on the budget shows for every member, even one that isn't theirs.
        var stranger = await db.SeedUserAsync();
        Assert.Contains(await _repo.ListCategoriesForBudgetAsync(stranger, profile, Ct), c => c.Id == keep.Id);
    }

    [Fact]
    public async Task SystemCategories_AreKeyedBySystemKey_AndTheirColorIsPerUser()
    {
        var system = await _repo.ListSystemCategoriesAsync(Ct);
        Assert.True(system.Count > 0);
        var id = system.First().Value;
        var alice = await db.SeedUserAsync();
        var bob = await db.SeedUserAsync();
        var shared = (await _repo.GetCategoryAsync(id, Ct)).Color;

        var recolored = await _repo.UpdateSystemCategoryColorAsync(id, alice, "#abcdef", Ct);
        Assert.Equal("#abcdef", recolored.Color);
        Assert.Equal("#123456", (await _repo.UpdateSystemCategoryColorAsync(id, alice, "#123456", Ct)).Color);

        Assert.Equal("#123456", (await _repo.ListCategoriesAsync(alice, Ct)).Single(c => c.Id == id).Color);
        Assert.Equal(shared, (await _repo.ListCategoriesAsync(bob, Ct)).Single(c => c.Id == id).Color);
        Assert.Equal(shared, (await _repo.GetCategoryAsync(id, Ct)).Color);

        var custom = await _repo.CreateCategoryAsync("Mine", alice, "#1", Ct);
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdateSystemCategoryColorAsync(custom.Id, alice, "#2", Ct));
    }

    // ── payment methods ──

    [Fact]
    public async Task PaymentMethods_CreateListUpdateBalanceAndLookups()
    {
        var user = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(user);
        var person = await db.SeedPersonAsync(profile);
        var asOf = new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

        var created = await _repo.CreatePaymentMethodAsync(new PaymentMethod { Name = "Visa", BudgetPersonId = person, UserId = user, Color = "#1", PlaidAccountId = "acc-1" }, Ct);
        Assert.Equal(("Visa", true, "acc-1"), (created.Name, created.IsActive, created.PlaidAccountId));
        Assert.Equal([created.Id], (await _repo.ListPaymentMethodsAsync(profile, Ct)).Select(m => m.Id));

        var renamed = await _repo.UpdatePaymentMethodAsync(created.Id, "Visa Gold", "#2", "gold", Ct);
        Assert.Equal(("Visa Gold", "gold"), (renamed.Name, renamed.Alias));

        await _repo.SetPaymentMethodBalanceAsync(created.Id, 123.45m, asOf, "manual", Ct);
        var read = await _repo.GetPaymentMethodAsync(created.Id, Ct);
        Assert.Equal((123.45m, asOf, "manual"), (read.BalanceOwed, read.BalanceAsOf, read.BalanceSource));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.SetPaymentMethodBalanceAsync(Guid.NewGuid(), 1m, asOf, "manual", Ct));

        Assert.Equal(created.Id, (await _repo.GetPaymentMethodByPlaidAccountIdAsync("acc-1", Ct))!.Id);
        Assert.Equal(created.Id, (await _repo.GetPaymentMethodByUserAndNameAsync(user, "Visa Gold", Ct))!.Id);
        await _repo.UpdatePaymentMethodPlaidAccountIdAsync(created.Id, "acc-2", Ct);
        Assert.Equal(created.Id, (await _repo.GetPaymentMethodByPlaidAccountIdAsync("acc-2", Ct))!.Id);
        await _repo.UpdatePaymentMethodPlaidAccountIdAsync(Guid.NewGuid(), "ignored", Ct);
        Assert.Null(await _repo.GetPaymentMethodByPlaidAccountIdAsync("acc-1", Ct));
    }

    [Fact]
    public async Task PaymentMethods_DeactivateClearsLinks_AndDeleteReassignsEverythingInTheProfile()
    {
        var user = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(user);
        var period = await db.SeedPeriodAsync(profile);
        var person = await db.SeedPersonAsync(profile);
        var from = await _repo.CreatePaymentMethodAsync(new PaymentMethod { Name = "From", BudgetPersonId = person, UserId = user }, Ct);
        var to = await _repo.CreatePaymentMethodAsync(new PaymentMethod { Name = "To", BudgetPersonId = person, UserId = user }, Ct);
        var tx = await AddAsync(period, 5m, tweak: t => t.PaymentMethodId = from.Id);
        var fe = await db.ScalarAsync<Guid>($"insert into fixed_expense (budget_profile_id, name, planned_amount, day_of_month, payment_method_id) values ('{profile}', 'Rent', 1, 1, '{from.Id}') returning id");

        await _repo.DeletePaymentMethodAndReassignAsync(from.Id, to.Id, profile, Ct);

        Assert.Equal(to.Id, (await _repo.GetTransactionAsync(tx.Id, Ct)).PaymentMethodId);
        Assert.Equal(to.Id, await db.ScalarAsync<Guid>($"select payment_method_id from fixed_expense where id = '{fe}'"));
        Assert.False((await _repo.GetPaymentMethodAsync(from.Id, Ct)).IsActive);

        await _repo.DeactivatePaymentMethodAsync(to.Id, Ct);
        Assert.True(await db.ScalarAsync<bool>($"select payment_method_id is null from fixed_expense where id = '{fe}'"));
        Assert.Empty(await _repo.ListPaymentMethodsAsync(profile, Ct));
    }

    [Fact]
    public async Task PaymentMethods_ActiveByPlaidItem()
    {
        var user = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(user);
        var person = await db.SeedPersonAsync(profile);
        var item = await new PlaidItemRepository(db.DataSource).CreateAsync(new PlaidItem { UserId = user, BudgetProfileId = profile, AccessToken = "t", ItemId = $"i-{Guid.NewGuid():N}" }, Ct);
        var linked = await _repo.CreatePaymentMethodAsync(new PaymentMethod { Name = "Linked", BudgetPersonId = person, UserId = user, PlaidItemId = item.Id }, Ct);
        await _repo.CreatePaymentMethodAsync(new PaymentMethod { Name = "Unlinked", BudgetPersonId = person, UserId = user }, Ct);

        Assert.Equal([linked.Id], (await _repo.ListActivePaymentMethodsByPlaidItemIdAsync(item.Id, Ct)).Select(m => m.Id));
    }
}
