using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure.Persistence;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

[Collection(PostgresCollection.Name)]
public sealed class BudgetProfileRepositoryTests(PostgresFixture db)
{
    private readonly BudgetProfileRepository _repo = new(db.DataSource);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private async Task<(Guid User, BudgetProfile Profile)> NewProfileAsync(string name = "Home")
    {
        var user = await db.SeedUserAsync();
        return (user, await _repo.CreateAsync(new BudgetProfile { UserId = user, Name = name }, Ct));
    }

    private Task<BudgetPerson> PersonAsync(Guid profile, Guid? userId = null, string name = "Pat", string role = "admin") =>
        _repo.AddPersonAsync(new BudgetPerson { BudgetProfileId = profile, UserId = userId, UserName = name, Role = role, Color = "#1" }, Ct);

    // ── profiles ──

    [Fact]
    public async Task Profile_CreateReadUpdateAndSettings()
    {
        var (user, profile) = await NewProfileAsync();

        Assert.Equal(("monthly", "calendar", true), (profile.Cycle, profile.PeriodMode, profile.AutoUpdatePlannedAmount));
        Assert.True(await _repo.ExistsByNameAndUserAsync("Home", user, Ct));
        Assert.False(await _repo.ExistsByNameAndUserAsync("Home", Guid.NewGuid(), Ct));

        var renamed = await _repo.UpdateAsync(profile.Id, "House", "weekly", Ct);
        Assert.Equal(("House", "weekly"), (renamed.Name, renamed.Cycle));
        Assert.False((await _repo.SetAutoUpdatePlannedAmountAsync(profile.Id, false, Ct)).AutoUpdatePlannedAmount);
        var paydays = await _repo.SetPeriodSettingsAsync(profile.Id, "paydays", 28, Ct);
        Assert.Equal((true, 28), (paydays.IsPaydays, paydays.PeriodCloseDay));
        Assert.Contains(profile.Id, await _repo.ListPaydaysProfileIdsAsync(Ct));

        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetByIdAsync(Guid.NewGuid(), Ct));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdateAsync(Guid.NewGuid(), "x", "monthly", Ct));
    }

    [Fact]
    public async Task Profile_ListsOwnedAndSharedOnes_NewestFirst_AndDeleteCascades()
    {
        var (owner, first) = await NewProfileAsync("First");
        var member = await db.SeedUserAsync();
        var second = await _repo.CreateAsync(new BudgetProfile { UserId = owner, Name = "Second" }, Ct);
        var (_, foreign) = await NewProfileAsync("Foreign");
        await PersonAsync(foreign.Id, member);

        Assert.Equal(["Second", "First"], (await _repo.ListByUserIdAsync(owner, Ct)).Select(p => p.Name));
        Assert.Equal([foreign.Id], (await _repo.ListByUserOrMemberAsync(member, Ct)).Select(p => p.Id));

        await _repo.DeleteAsync(first.Id, Ct);
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetByIdAsync(first.Id, Ct));
        Assert.Equal(second.Id, (await _repo.ListByUserIdAsync(owner, Ct)).Single().Id);
    }

    [Fact]
    public async Task PaymentMethodIds_ForAProfile_AndBulkDelete()
    {
        var (user, profile) = await NewProfileAsync();
        var person = await PersonAsync(profile.Id, user);
        var transactions = new TransactionRepository(db.DataSource);
        var method = await transactions.CreatePaymentMethodAsync(new PaymentMethod { Name = "Cash", BudgetPersonId = person.Id, UserId = user }, Ct);

        Assert.Equal([method.Id], await _repo.ListPaymentMethodIdsByBudgetProfileAsync(profile.Id, Ct));
        await _repo.DeletePaymentMethodsByIdsAsync([], Ct);
        await _repo.DeletePaymentMethodsByIdsAsync([method.Id], Ct);
        Assert.Empty(await _repo.ListPaymentMethodIdsByBudgetProfileAsync(profile.Id, Ct));
        Assert.Equal(person.Id, await _repo.GetPaymentMethodBudgetPersonIdAsync(await NewMethodAsync(person.Id, user), Ct));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetPaymentMethodBudgetPersonIdAsync(Guid.NewGuid(), Ct));
    }

    private async Task<Guid> NewMethodAsync(int? person, Guid user) =>
        (await new TransactionRepository(db.DataSource).CreatePaymentMethodAsync(new PaymentMethod { Name = "M", BudgetPersonId = person, UserId = user }, Ct)).Id;

    // ── income ──

    [Fact]
    public async Task IncomeSources_CrudClearStartsPeriodAndEffectiveTo()
    {
        var (_, profile) = await NewProfileAsync();
        var person = await PersonAsync(profile.Id);
        var added = await _repo.AddIncomeSourceAsync(new IncomeSource
        {
            BudgetProfileId = profile.Id, BudgetPersonId = person.Id, Name = "Salary", DefaultAmount = 2500.5m, PaymentFrequency = "bi_weekly",
            AnchorDate = new DateOnly(2026, 8, 7), StartsPeriod = true, EffectiveFrom = new DateOnly(2026, 8, 1),
        }, Ct);
        var other = await _repo.AddIncomeSourceAsync(new IncomeSource { BudgetProfileId = profile.Id, BudgetPersonId = person.Id, Name = "Side", StartsPeriod = true }, Ct);

        Assert.Equal((2500.5m, new DateOnly(2026, 8, 7), true, true), (added.DefaultAmount, added.AnchorDate!.Value, added.StartsPeriod, added.AdjustForWeekends));
        await _repo.ClearStartsPeriodAsync(profile.Id, person.Id, other.Id, Ct);
        var listed = await _repo.ListIncomeSourcesAsync(profile.Id, Ct);
        Assert.Equal([false, true], listed.Select(s => s.StartsPeriod));

        added.Name = "Salary 2"; added.DefaultAmount = 3000m; added.EarlyArrivalToleranceDays = 2;
        var updated = await _repo.UpdateIncomeSourceAsync(added, Ct);
        Assert.Equal(("Salary 2", 3000m, 2), (updated.Name, updated.DefaultAmount, updated.EarlyArrivalToleranceDays));

        await _repo.SetIncomeSourceEffectiveToAsync(added.Id, new DateOnly(2026, 12, 31), Ct);
        Assert.Equal(new DateOnly(2026, 12, 31), (await _repo.ListIncomeSourcesAsync(profile.Id, Ct)).First().EffectiveTo);

        await _repo.DeleteIncomeSourceAsync(added.Id, Guid.NewGuid(), Ct);
        Assert.Equal(2, (await _repo.ListIncomeSourcesAsync(profile.Id, Ct)).Count);
        await _repo.DeleteIncomeSourceAsync(added.Id, profile.Id, Ct);
        Assert.Single(await _repo.ListIncomeSourcesAsync(profile.Id, Ct));
        added.BudgetProfileId = Guid.NewGuid();
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdateIncomeSourceAsync(added, Ct));
    }

    [Fact]
    public async Task IncomeEntries_CreateListAndUpdateAmount()
    {
        var (_, profile) = await NewProfileAsync();
        var period = await db.SeedPeriodAsync(profile.Id);
        var entry = await _repo.CreateIncomeEntryAsync(new IncomeEntry { BudgetPeriodId = period, Name = "Pay", Amount = 100m }, Ct);

        Assert.Equal([entry.Id], (await _repo.ListIncomeEntriesAsync(period, Ct)).Select(e => e.Id));
        Assert.Equal(150.25m, (await _repo.UpdateIncomeEntryAsync(entry.Id, period, 150.25m, Ct)).Amount);
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdateIncomeEntryAsync(entry.Id, Guid.NewGuid(), 1m, Ct));
    }

    // ── savings ──

    [Fact]
    public async Task Savings_CrudKeepsPaymentDays_AndTaxReserveUpsertsOnePerPerson()
    {
        var (_, profile) = await NewProfileAsync();
        var person = await PersonAsync(profile.Id);
        var added = await _repo.AddSavingsSourceAsync(new SavingsSource { BudgetProfileId = profile.Id, BudgetPersonId = person.Id, Name = "Emergency", Amount = 200m, PaymentDays = [1, 15] }, Ct);

        Assert.Equal([1, 15], added.PaymentDays);
        Assert.Equal(200m, (await _repo.GetSavingsSourceAsync(added.Id, profile.Id, Ct)).Amount);
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetSavingsSourceAsync(added.Id, Guid.NewGuid(), Ct));

        added.Name = "Rainy day"; added.Amount = 250m; added.PaymentDays = [];
        var updated = await _repo.UpdateSavingsSourceAsync(added, Ct);
        Assert.Equal(("Rainy day", 250m, 0), (updated.Name, updated.Amount, updated.PaymentDays.Length));

        var first = await _repo.UpsertTaxReserveSavingsSourceAsync(profile.Id, person.Id, 100m, 70m, 30m, Ct);
        var again = await _repo.UpsertTaxReserveSavingsSourceAsync(profile.Id, person.Id, 120m, 80m, 40m, Ct);
        Assert.Equal(first.Id, again.Id);
        Assert.Equal((120m, 80m, 40m, true, "Future Tax Payment"), (again.Amount, again.FederalAmount, again.StateAmount, again.IsTaxReserve, again.Name));
        Assert.Equal(2, (await _repo.ListSavingsSourcesAsync(profile.Id, Ct)).Count);

        await _repo.DeleteTaxReserveSavingsSourceAsync(profile.Id, Ct);
        await _repo.DeleteSavingsSourceAsync(added.Id, profile.Id, Ct);
        Assert.Empty(await _repo.ListSavingsSourcesAsync(profile.Id, Ct));
    }

    // ── periods ──

    [Fact]
    public async Task Periods_CreateLookupArchiveAndExpiry()
    {
        var (_, profile) = await NewProfileAsync();
        var first = await _repo.CreatePeriodAsync(new BudgetPeriod { BudgetProfileId = profile.Id, StartDate = new DateOnly(2026, 7, 1), EndDate = new DateOnly(2026, 7, 31) }, Ct);
        var second = await _repo.CreatePeriodAsync(new BudgetPeriod { BudgetProfileId = profile.Id, StartDate = new DateOnly(2026, 8, 1), EndDate = new DateOnly(2026, 8, 31), EndConfirmed = false }, Ct);

        Assert.False(second.EndConfirmed);
        Assert.Equal([second.Id, first.Id], (await _repo.ListPeriodsAsync(profile.Id, Ct)).Select(p => p.Id));
        Assert.Equal(second.Id, (await _repo.GetLatestPeriodAsync(profile.Id, Ct)).Id);
        Assert.Equal(first.Id, (await _repo.GetPeriodByDateAsync(profile.Id, new DateOnly(2026, 7, 15), Ct))!.Id);
        Assert.Null(await _repo.GetPeriodByDateAsync(profile.Id, new DateOnly(2027, 1, 1), Ct));
        Assert.Equal(first.Id, (await _repo.GetPeriodByIdAsync(first.Id, Ct)).Id);

        await _repo.UpdatePeriodDatesAsync(second.Id, new DateOnly(2026, 8, 3), new DateOnly(2026, 9, 2), true, Ct);
        var moved = await _repo.GetPeriodByIdAsync(second.Id, Ct);
        Assert.Equal((new DateOnly(2026, 8, 3), new DateOnly(2026, 9, 2), true), (moved.StartDate, moved.EndDate, moved.EndConfirmed));
        await _repo.ArchivePeriodAsync(first.Id, Ct);
        Assert.True((await _repo.GetPeriodByIdAsync(first.Id, Ct)).IsArchived);

        Assert.Contains(profile.Id, await _repo.ListProfileIdsWithExpiredPeriodAsync(new DateOnly(2026, 9, 2), Ct));
        Assert.DoesNotContain(profile.Id, await _repo.ListProfileIdsWithExpiredPeriodAsync(new DateOnly(2026, 9, 1), Ct));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetLatestPeriodAsync(Guid.NewGuid(), Ct));
    }

    // ── people ──

    [Fact]
    public async Task People_AddLookupAndPreferenceUpdates()
    {
        var (owner, profile) = await NewProfileAsync();
        var person = await PersonAsync(profile.Id, owner, "Owner");

        Assert.Equal(("Owner", "admin", true, false), (person.UserName, person.Role, person.ManualMatchReviewEnabled, person.FocusedViewEnabled));
        Assert.True(await _repo.ExistsPersonAsync(profile.Id, "Owner", Ct));
        Assert.False(await _repo.ExistsPersonAsync(profile.Id, "Nobody", Ct));
        Assert.True(await _repo.ExistsPersonForUserAsync(profile.Id, owner, Ct));
        Assert.Equal(person.Id, (await _repo.GetPersonByUserIdAsync(profile.Id, owner, Ct)).Id);
        Assert.Equal(person.Id, (await _repo.GetPersonAsync(person.Id, profile.Id, Ct)).Id);
        Assert.Equal(person.Id, (await _repo.GetPersonByIdAsync(person.Id, Ct)).Id);

        Assert.Equal("#9", (await _repo.UpdatePersonColorAsync(person.Id, profile.Id, "#9", Ct)).Color);
        Assert.Equal("viewer", (await _repo.UpdatePersonRoleAsync(person.Id, profile.Id, "viewer", Ct)).Role);
        var prefs = await _repo.UpdatePersonPreferencesAsync(profile.Id, owner, "bar", "pie", Ct);
        Assert.Equal(("bar", "pie"), (prefs.PlanChartType, prefs.OverviewChartType));
        Assert.False((await _repo.UpdatePersonManualMatchReviewPreferenceAsync(profile.Id, owner, false, Ct)).ManualMatchReviewEnabled);
        Assert.True((await _repo.UpdatePersonFocusedViewPreferenceAsync(profile.Id, owner, true, Ct)).FocusedViewEnabled);

        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdatePersonColorAsync(person.Id, Guid.NewGuid(), "#1", Ct));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetPersonByUserIdAsync(profile.Id, Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task People_LinkAndSoftRemove_DeactivateTheirPaymentMethods()
    {
        var (_, profile) = await NewProfileAsync();
        var guest = await PersonAsync(profile.Id, null, "Guest", "collaborator");
        var newcomer = await db.SeedUserAsync();

        var linked = await _repo.LinkPersonToUserAsync(guest.Id, newcomer, "viewer", Ct);
        Assert.Equal((newcomer, "viewer"), (linked.UserId!.Value, linked.Role));

        var method = await NewMethodAsync(guest.Id, newcomer);
        await _repo.SoftRemovePersonAsync(guest.Id, profile.Id, Ct);
        Assert.Empty(await _repo.ListPeopleAsync(profile.Id, Ct));
        Assert.False(await new TransactionRepository(db.DataSource).GetPaymentMethodAsync(method, Ct) is { IsActive: true });
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.LinkPersonToUserAsync(guest.Id, newcomer, "viewer", Ct));
    }

    [Fact]
    public async Task CategoryUsableInBudget_SystemOwnOwnerMemberAndAlreadyUsed_YesStrangersNo()
    {
        var tx = new TransactionRepository(db.DataSource);
        var (owner, profile) = await NewProfileAsync();
        var member = await db.SeedUserAsync();
        await PersonAsync(profile.Id, member, "Member");
        var stranger = await db.SeedUserAsync();
        var outsider = await db.SeedUserAsync();

        var system = (await tx.ListSystemCategoriesAsync(Ct)).First().Value;
        var ownerCat = (await tx.CreateCategoryAsync("OwnerCat", owner, "#1", Ct)).Id;
        var memberCat = (await tx.CreateCategoryAsync("MemberCat", member, "#1", Ct)).Id;
        var strangerCat = (await tx.CreateCategoryAsync("StrangerCat", stranger, "#1", Ct)).Id;

        Assert.True(await _repo.CategoryUsableInBudgetAsync(system, profile.Id, outsider, Ct));
        Assert.True(await _repo.CategoryUsableInBudgetAsync(strangerCat, profile.Id, stranger, Ct));
        Assert.True(await _repo.CategoryUsableInBudgetAsync(ownerCat, profile.Id, member, Ct));
        Assert.True(await _repo.CategoryUsableInBudgetAsync(memberCat, profile.Id, owner, Ct));
        Assert.False(await _repo.CategoryUsableInBudgetAsync(strangerCat, profile.Id, owner, Ct));

        // Someone else's category stays usable once the budget already uses it.
        var period = await db.SeedPeriodAsync(profile.Id);
        await tx.CreateTransactionAsync(new Transaction { Name = "t", Amount = 1m, PlannedAmount = 1m, BudgetPeriodId = period, CategoryId = strangerCat, TransactionTypeId = 2, TransactionFrequencyId = 1 }, Ct);
        Assert.True(await _repo.CategoryUsableInBudgetAsync(strangerCat, profile.Id, owner, Ct));

        var (_, otherProfile) = await NewProfileAsync("Other");
        Assert.False(await _repo.CategoryUsableInBudgetAsync(ownerCat, otherProfile.Id, stranger, Ct));
        Assert.False(await _repo.CategoryUsableInBudgetAsync(int.MaxValue, profile.Id, owner, Ct));
    }

    [Fact]
    public async Task PaymentMethodInBudget_OnlyForMethodsOfThatBudgetsPeople()
    {
        var (owner, profile) = await NewProfileAsync();
        var person = await PersonAsync(profile.Id, owner, "Owner");
        var mine = await NewMethodAsync(person.Id, owner);
        var (otherOwner, other) = await NewProfileAsync("Other");
        var otherPerson = await PersonAsync(other.Id, otherOwner, "Other");
        var theirs = await NewMethodAsync(otherPerson.Id, otherOwner);
        var orphan = await NewMethodAsync(null, owner);

        Assert.True(await _repo.PaymentMethodInBudgetAsync(mine, profile.Id, Ct));
        Assert.False(await _repo.PaymentMethodInBudgetAsync(theirs, profile.Id, Ct));
        Assert.False(await _repo.PaymentMethodInBudgetAsync(orphan, profile.Id, Ct));
        Assert.False(await _repo.PaymentMethodInBudgetAsync(Guid.NewGuid(), profile.Id, Ct));
    }

    [Fact]
    public async Task LinkPersonToUser_NeverOverwritesAPersonWhoIsAlreadyLinked()
    {
        var (owner, profile) = await NewProfileAsync();
        var linked = await PersonAsync(profile.Id, owner, "Owner", "admin");
        var attacker = await db.SeedUserAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => _repo.LinkPersonToUserAsync(linked.Id, attacker, "viewer", Ct));

        var after = await _repo.GetPersonAsync(linked.Id, profile.Id, Ct);
        Assert.Equal((owner, "admin"), (after.UserId!.Value, after.Role));
    }

    [Fact]
    public async Task People_SoftRemoveAndReassign_MovesTransactionsAndIncome()
    {
        var (user, profile) = await NewProfileAsync();
        var period = await db.SeedPeriodAsync(profile.Id);
        var leaving = await PersonAsync(profile.Id, null, "Leaving");
        var staying = await PersonAsync(profile.Id, user, "Staying");
        var oldMethod = await NewMethodAsync(leaving.Id, user);
        var newMethod = await NewMethodAsync(staying.Id, user);
        var transactions = new TransactionRepository(db.DataSource);
        var tx = await transactions.CreateTransactionAsync(new Transaction { Name = "Lunch", Amount = 9m, BudgetPeriodId = period, PaymentMethodId = oldMethod, Date = new DateOnly(2026, 8, 3) }, Ct);
        var entry = await _repo.CreateIncomeEntryAsync(new IncomeEntry { BudgetPeriodId = period, BudgetPersonId = leaving.Id, Name = "Pay", Amount = 5m }, Ct);

        await _repo.SoftRemovePersonAndReassignAsync(leaving.Id, profile.Id, newMethod, staying.Id, Ct);

        Assert.Equal(newMethod, (await transactions.GetTransactionAsync(tx.Id, Ct)).PaymentMethodId);
        Assert.Equal(staying.Id, (await _repo.ListIncomeEntriesAsync(period, Ct)).Single(e => e.Id == entry.Id).BudgetPersonId);
        Assert.Equal([staying.Id], (await _repo.ListPeopleAsync(profile.Id, Ct)).Select(p => p.Id));
        Assert.False((await transactions.GetPaymentMethodAsync(oldMethod, Ct)).IsActive);
    }
}
