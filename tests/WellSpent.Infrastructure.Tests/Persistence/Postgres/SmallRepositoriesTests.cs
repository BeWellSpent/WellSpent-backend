using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure.Persistence;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

[Collection(PostgresCollection.Name)]
public sealed class AppAttestRepositoryTests(PostgresFixture db)
{
    private readonly AppAttestRepository _repo = new(db.DataSource);

    [Fact]
    public async Task Challenge_CanBeConsumedOnce_AndNotAfterExpiry()
    {
        var ok = $"c-{Guid.NewGuid():N}";
        var expired = $"c-{Guid.NewGuid():N}";
        await _repo.CreateChallengeAsync(ok, DateTime.UtcNow.AddMinutes(5), CancellationToken.None);
        await _repo.CreateChallengeAsync(expired, DateTime.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.True(await _repo.ConsumeChallengeAsync(ok, DateTime.UtcNow, CancellationToken.None));
        Assert.False(await _repo.ConsumeChallengeAsync(ok, DateTime.UtcNow, CancellationToken.None));
        Assert.False(await _repo.ConsumeChallengeAsync(expired, DateTime.UtcNow, CancellationToken.None));
    }

    [Fact]
    public async Task CreateChallenge_PurgesChallengesExpiredOverAnHourAgo()
    {
        var old = $"c-{Guid.NewGuid():N}";
        await _repo.CreateChallengeAsync(old, DateTime.UtcNow.AddHours(-2), CancellationToken.None);
        await _repo.CreateChallengeAsync($"c-{Guid.NewGuid():N}", DateTime.UtcNow.AddMinutes(5), CancellationToken.None);

        Assert.Equal(0, await db.ScalarAsync<long>($"select count(*) from app_attest_challenge where challenge = '{old}'"));
    }

    [Fact]
    public async Task SaveKey_InsertsThenUpdates_AndCounterOnlyRises()
    {
        var keyId = $"k-{Guid.NewGuid():N}";
        await _repo.SaveKeyAsync(new AppAttestKey { KeyId = keyId, PublicKey = [1, 2, 3], SignCount = 0, Environment = "development" }, CancellationToken.None);
        await _repo.SaveKeyAsync(new AppAttestKey { KeyId = keyId, PublicKey = [9, 9], SignCount = 0, Environment = "production" }, CancellationToken.None);

        var key = await _repo.GetKeyAsync(keyId, CancellationToken.None);
        Assert.NotNull(key);
        Assert.Equal(new byte[] { 9, 9 }, key.PublicKey);
        Assert.Equal("production", key.Environment);
        Assert.Null(key.LastUsedAt);

        Assert.True(await _repo.AdvanceCounterAsync(keyId, 5, DateTime.UtcNow, CancellationToken.None));
        Assert.False(await _repo.AdvanceCounterAsync(keyId, 5, DateTime.UtcNow, CancellationToken.None));
        Assert.False(await _repo.AdvanceCounterAsync(keyId, 3, DateTime.UtcNow, CancellationToken.None));
        Assert.Equal(5, (await _repo.GetKeyAsync(keyId, CancellationToken.None))!.SignCount);
        Assert.Null(await _repo.GetKeyAsync("missing", CancellationToken.None));
    }
}

[Collection(PostgresCollection.Name)]
public sealed class BudgetPeriodPlanRepositoryTests(PostgresFixture db)
{
    private readonly BudgetPeriodPlanRepository _repo = new(db.DataSource);

    [Fact]
    public async Task AddRange_ThenListAndExists_RoundTripsNullPerson()
    {
        var profile = await db.SeedProfileAsync();
        var period = await db.SeedPeriodAsync(profile);
        var other = await db.SeedPeriodAsync(profile);
        var person = await db.SeedPersonAsync(profile);
        var category = await db.AnyCategoryAsync();

        Assert.False(await _repo.ExistsAsync(period, CancellationToken.None));
        await _repo.AddRangeAsync([
            new BudgetPeriodPlan { BudgetPeriodId = period, CategoryId = category, BudgetPersonId = null, PlannedAmount = 120.5m },
            new BudgetPeriodPlan { BudgetPeriodId = period, CategoryId = category, BudgetPersonId = person, PlannedAmount = 60m },
        ], CancellationToken.None);
        await _repo.AddRangeAsync([], CancellationToken.None);

        var listed = await _repo.ListAsync([period, other], CancellationToken.None);
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, r => r.BudgetPersonId is null && r.PlannedAmount == 120.5m);
        Assert.Contains(listed, r => r.BudgetPersonId == person && r.PlannedAmount == 60m);
        Assert.True(await _repo.ExistsAsync(period, CancellationToken.None));
        Assert.False(await _repo.ExistsAsync(other, CancellationToken.None));
    }
}

[Collection(PostgresCollection.Name)]
public sealed class ExpenseAllocationRepositoryTests(PostgresFixture db)
{
    private readonly ExpenseAllocationRepository _repo = new(db.DataSource);

    [Fact]
    public async Task Upsert_UpdatesTheSameRow_ForANullPerson_AndDeleteIsScopedToTheProfile()
    {
        var profile = await db.SeedProfileAsync();
        var category = await db.AnyCategoryAsync();

        var first = await _repo.UpsertAsync(profile, category, null, 100m, CancellationToken.None);
        var second = await _repo.UpsertAsync(profile, category, null, 250.25m, CancellationToken.None);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(250.25m, second.PlannedAmount);
        Assert.Single(await _repo.ListAsync(profile, CancellationToken.None));

        await _repo.DeleteAsync(first.Id, Guid.NewGuid(), CancellationToken.None);
        Assert.Single(await _repo.ListAsync(profile, CancellationToken.None));
        await _repo.DeleteAsync(first.Id, profile, CancellationToken.None);
        Assert.Empty(await _repo.ListAsync(profile, CancellationToken.None));
    }

    [Fact]
    public async Task Upsert_KeepsPeopleApart()
    {
        var profile = await db.SeedProfileAsync();
        var person = await db.SeedPersonAsync(profile);
        var category = await db.AnyCategoryAsync();

        await _repo.UpsertAsync(profile, category, null, 1m, CancellationToken.None);
        await _repo.UpsertAsync(profile, category, person, 2m, CancellationToken.None);

        Assert.Equal(2, (await _repo.ListAsync(profile, CancellationToken.None)).Count);
    }
}

[Collection(PostgresCollection.Name)]
public sealed class InviteRepositoryTests(PostgresFixture db)
{
    private readonly InviteRepository _repo = new(db.DataSource);

    [Fact]
    public async Task Create_FillsDbGeneratedFields_AndLookupsAndStatusUpdateWork()
    {
        var profile = await db.SeedProfileAsync();
        var created = await _repo.CreateAsync(new BudgetInvite
        {
            BudgetProfileId = profile, Email = "guest@example.com", Role = "viewer", Status = "pending",
            InvitedBy = db.UserId, ExpiresAt = DateTime.UtcNow.AddDays(7),
        }, CancellationToken.None);

        Assert.NotEqual(Guid.Empty, created.Id);
        Assert.NotEqual(Guid.Empty, created.Token);
        Assert.NotEqual(default, created.CreatedAt);
        Assert.Equal(created.Id, (await _repo.GetByTokenAsync(created.Token, CancellationToken.None)).Id);
        Assert.Equal(created.Token, (await _repo.GetByIdAsync(created.Id, CancellationToken.None)).Token);
        Assert.Single(await _repo.ListByProfileAsync(profile, CancellationToken.None));

        var updated = await _repo.UpdateStatusAsync(created.Id, "accepted", CancellationToken.None);
        Assert.Equal("accepted", updated.Status);
    }

    [Fact]
    public async Task CountSince_CountsEveryStatus_ForTheInviterAndForTheBudget_AndIgnoresOlderOnes()
    {
        var profile = await db.SeedProfileAsync();
        var otherProfile = await db.SeedProfileAsync();
        async Task<BudgetInvite> Invite(Guid budget) => await _repo.CreateAsync(new BudgetInvite
        {
            BudgetProfileId = budget, Email = "guest@example.com", Role = "viewer", Status = "pending",
            InvitedBy = db.UserId, ExpiresAt = DateTime.UtcNow.AddDays(7),
        }, CancellationToken.None);
        var first = await Invite(profile);
        await Invite(profile);
        await Invite(otherProfile);
        await _repo.UpdateStatusAsync(first.Id, "cancelled", CancellationToken.None);

        var since = DateTime.UtcNow.AddMinutes(-5);
        Assert.Equal(2, await _repo.CountByProfileSinceAsync(profile, since, CancellationToken.None));
        Assert.Equal(1, await _repo.CountByProfileSinceAsync(otherProfile, since, CancellationToken.None));
        Assert.True(await _repo.CountByInviterSinceAsync(db.UserId, since, CancellationToken.None) >= 3);
        Assert.Equal(0, await _repo.CountByInviterSinceAsync(db.UserId, DateTime.UtcNow.AddMinutes(5), CancellationToken.None));
        Assert.Equal(0, await _repo.CountByInviterSinceAsync(Guid.NewGuid(), since, CancellationToken.None));
    }

    [Fact]
    public async Task MissingInvite_ThrowsNotFound()
    {
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetByIdAsync(Guid.NewGuid(), CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetByTokenAsync(Guid.NewGuid(), CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdateStatusAsync(Guid.NewGuid(), "x", CancellationToken.None));
    }
}

[Collection(PostgresCollection.Name)]
public sealed class RefreshTokenRepositoryTests(PostgresFixture db)
{
    private readonly RefreshTokenRepository _repo = new(db.DataSource);

    [Fact]
    public async Task Issue_ReplacesTheActiveTokenForTheSameDevice_ButNotOtherDevices()
    {
        var user = await db.SeedUserAsync();
        var first = await _repo.IssueAsync(user, "dev-a", $"h-{Guid.NewGuid():N}", 86400, DateTime.UtcNow.AddDays(1), CancellationToken.None);
        var other = await _repo.IssueAsync(user, "dev-b", $"h-{Guid.NewGuid():N}", 86400, DateTime.UtcNow.AddDays(1), CancellationToken.None);
        var second = await _repo.IssueAsync(user, "dev-a", $"h-{Guid.NewGuid():N}", 86400, DateTime.UtcNow.AddDays(1), CancellationToken.None);

        Assert.NotNull((await _repo.GetByHashAsync(first.TokenHash, CancellationToken.None))!.RevokedAt);
        Assert.Null((await _repo.GetByHashAsync(second.TokenHash, CancellationToken.None))!.RevokedAt);
        Assert.Null((await _repo.GetByHashAsync(other.TokenHash, CancellationToken.None))!.RevokedAt);
        Assert.Equal(86400, second.LifetimeSeconds);
    }

    [Fact]
    public async Task SessionStart_IsNowForANewLogin_AndCarriedThroughRotation()
    {
        var user = await db.SeedUserAsync();
        var login = await _repo.IssueAsync(user, "dev-a", $"h-{Guid.NewGuid():N}", 86400, DateTime.UtcNow.AddDays(1), CancellationToken.None);
        Assert.True(DateTime.UtcNow - login.SessionStartedAt < TimeSpan.FromMinutes(1));

        var started = DateTime.UtcNow.AddDays(-100);
        var rotated = await _repo.IssueAsync(user, "dev-a", $"h-{Guid.NewGuid():N}", 86400, DateTime.UtcNow.AddDays(1), CancellationToken.None, started);

        Assert.Equal(started, rotated.SessionStartedAt, TimeSpan.FromSeconds(1));
        Assert.Equal(started, (await _repo.GetByHashAsync(rotated.TokenHash, CancellationToken.None))!.SessionStartedAt, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Revoke_KeepsTheFirstRevocationTime_AndRevokeAllForUserClearsEverything()
    {
        var user = await db.SeedUserAsync();
        var a = await _repo.IssueAsync(user, "dev-a", $"h-{Guid.NewGuid():N}", 60, DateTime.UtcNow.AddDays(1), CancellationToken.None);
        var b = await _repo.IssueAsync(user, "dev-b", $"h-{Guid.NewGuid():N}", 60, DateTime.UtcNow.AddDays(1), CancellationToken.None);

        await _repo.RevokeAsync(a.Id, CancellationToken.None);
        var firstRevoked = (await _repo.GetByHashAsync(a.TokenHash, CancellationToken.None))!.RevokedAt;
        await Task.Delay(20);
        await _repo.RevokeAsync(a.Id, CancellationToken.None);
        Assert.Equal(firstRevoked, (await _repo.GetByHashAsync(a.TokenHash, CancellationToken.None))!.RevokedAt);

        await _repo.RevokeAllForUserAsync(user, CancellationToken.None);
        Assert.NotNull((await _repo.GetByHashAsync(b.TokenHash, CancellationToken.None))!.RevokedAt);
        Assert.Null(await _repo.GetByHashAsync("nope", CancellationToken.None));
    }
}

[Collection(PostgresCollection.Name)]
public sealed class TransferSuggestionRepositoryTests(PostgresFixture db)
{
    private readonly TransferSuggestionRepository _repo = new(db.DataSource);

    [Fact]
    public async Task Create_ListPending_Get_AndResolve_RoundTripItems()
    {
        var profile = await db.SeedProfileAsync();
        var period = await db.SeedPeriodAsync(profile);
        var t1 = await db.SeedTransactionAsync(period, "Zelle out", -50m, "transfer");
        var t2 = await db.SeedTransactionAsync(period, "Zelle in", 50m, "transfer");

        var unsuggested = await _repo.ListUnsuggestedTransfersAsync(profile, CancellationToken.None);
        Assert.Equal([t1, t2], unsuggested.Select(t => t.Id).OrderBy(i => i == t1 ? 0 : 1));

        var suggestion = new TransferSuggestion
        {
            BudgetProfileId = profile, Kind = TransferSuggestion.Pair, Description = "pair",
            Items = [new TransferSuggestionTransaction { TransactionId = t1 }, new TransferSuggestionTransaction { TransactionId = t2 }],
        };
        await _repo.CreateAsync([suggestion], CancellationToken.None);

        Assert.Empty(await _repo.ListUnsuggestedTransfersAsync(profile, CancellationToken.None));
        var pending = await _repo.ListPendingAsync(profile, CancellationToken.None);
        Assert.Single(pending);
        Assert.Equal(2, pending[0].Items.Count);
        Assert.Equal(2, (await _repo.GetAsync(suggestion.Id, CancellationToken.None)).Items.Count);
        Assert.Equal(2, (await _repo.ListTransactionsAsync([t1, t2], CancellationToken.None)).Count);

        await _repo.MarkResolvedAsync(suggestion.Id, TransferSuggestion.MyAccounts, db.UserId, CancellationToken.None);
        Assert.Empty(await _repo.ListPendingAsync(profile, CancellationToken.None));
        var resolved = await _repo.GetAsync(suggestion.Id, CancellationToken.None);
        Assert.Equal("resolved", resolved.Status);
        Assert.Equal(db.UserId, resolved.ResolvedBy);
        Assert.NotNull(resolved.ResolvedAt);
    }

    [Fact]
    public async Task Get_Missing_ThrowsNotFound() =>
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetAsync(Guid.NewGuid(), CancellationToken.None));
}

[Collection(PostgresCollection.Name)]
public sealed class TransactionReviewRepositoryTests(PostgresFixture db)
{
    private readonly TransactionReviewRepository _repo = new(db.DataSource);

    [Fact]
    public async Task List_IncludesPendingReviewsInClosedPeriods_ButNotDismissed() // #120
    {
        var profile = await db.SeedProfileAsync();
        var closed = await db.SeedPeriodAsync(profile, archived: true);
        async Task<TransactionReview> Review(string status)
        {
            var spend = await db.SeedTransactionAsync(closed, "Zelle", 1850m, "transfer");
            var bill = await db.SeedTransactionAsync(closed, "Rent", 1850m);
            var review = await _repo.UpsertAsync(closed, spend, bill, 90m, CancellationToken.None);
            await _repo.UpdateStatusAsync(review.Id, status, CancellationToken.None);
            return review;
        }
        var pending = await Review("pending");
        await Review("dismissed");

        var listed = await _repo.ListAsync(profile, CancellationToken.None);

        var row = Assert.Single(listed);
        Assert.Equal(pending.Id, row.Id);
        Assert.Equal("Zelle", row.TransactionName);
        Assert.Equal("Rent", row.MatchedTransactionName);
        Assert.Equal(1850m, row.TransactionAmount);
        Assert.Equal(new DateOnly(2026, 8, 10), row.TransactionDate);
        Assert.False(row.TransactionImported);
    }

    [Fact]
    public async Task Upsert_ResetsAnExistingReviewToPending_AndGuardedWritesOnlyTouchPending()
    {
        var profile = await db.SeedProfileAsync();
        var period = await db.SeedPeriodAsync(profile);
        var tx = await db.SeedTransactionAsync(period, "Coffee", 4m);
        var billA = await db.SeedTransactionAsync(period, "A", 4m);
        var billB = await db.SeedTransactionAsync(period, "B", 4m);

        var review = await _repo.UpsertAsync(period, tx, billA, 70m, CancellationToken.None);
        await _repo.UpdateStatusAsync(review.Id, "confirmed", CancellationToken.None);
        var again = await _repo.UpsertAsync(period, tx, billB, 80m, CancellationToken.None);

        Assert.Equal(review.Id, again.Id);
        Assert.Equal("pending", again.Status);
        Assert.Equal(billB, again.MatchedTransactionId);

        await _repo.UpdateScoreIfPendingAsync(review.Id, 95m, CancellationToken.None);
        Assert.Equal(95m, (await _repo.GetByIdAsync(review.Id, CancellationToken.None)).MatchScore);
        await _repo.UpdateStatusAsync(review.Id, "confirmed", CancellationToken.None);
        await _repo.UpdateScoreIfPendingAsync(review.Id, 10m, CancellationToken.None);
        await _repo.DeleteIfPendingAsync(review.Id, CancellationToken.None);
        Assert.Equal(95m, (await _repo.GetByIdAsync(review.Id, CancellationToken.None)).MatchScore);

        Assert.Single(await _repo.ListByMatchedTransactionIdAsync(billB, CancellationToken.None));
        await _repo.DismissConfirmedByMatchedTransactionAsync(billB, CancellationToken.None);
        Assert.Equal("dismissed", (await _repo.GetByTransactionIdAsync(tx, CancellationToken.None))!.Status);
        await _repo.UpdateStatusAsync(review.Id, "pending", CancellationToken.None);
        await _repo.DeleteIfPendingAsync(review.Id, CancellationToken.None);
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetByIdAsync(review.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Aliases_AreIdempotentToCreate_AndDeletable()
    {
        var profile = await db.SeedProfileAsync();
        var fixedExpense = await db.ScalarAsync<Guid>($"insert into fixed_expense (budget_profile_id, name, planned_amount, day_of_month) values ('{profile}', 'Rent', 100, 1) returning id");

        await _repo.CreateAliasAsync(fixedExpense, "landlord", CancellationToken.None);
        await _repo.CreateAliasAsync(fixedExpense, "landlord", CancellationToken.None);
        await _repo.CreateAliasAsync(fixedExpense, "zelle", CancellationToken.None);
        Assert.Equal(["landlord", "zelle"], (await _repo.ListAliasesAsync(fixedExpense, CancellationToken.None)).Order());

        await _repo.DeleteAliasAsync(fixedExpense, "landlord", CancellationToken.None);
        Assert.Equal(["zelle"], await _repo.ListAliasesAsync(fixedExpense, CancellationToken.None));
    }
}
