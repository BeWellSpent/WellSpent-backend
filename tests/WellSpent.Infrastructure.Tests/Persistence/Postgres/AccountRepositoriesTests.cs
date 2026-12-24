using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure.Persistence;

namespace WellSpent.Infrastructure.Tests.Persistence.Postgres;

[Collection(PostgresCollection.Name)]
public sealed class NotificationRepositoryTests(PostgresFixture db)
{
    private readonly NotificationRepository _repo = new(db.DataSource);

    [Fact]
    public async Task Create_List_UnreadCount_AndMarkRead()
    {
        var user = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(user);
        var a = await _repo.CreateAsync(new Notification { UserId = user, BudgetProfileId = profile, AlertType = "new_transaction", Title = "A" }, CancellationToken.None);
        await _repo.CreateAsync(new Notification { UserId = user, BudgetProfileId = null, AlertType = "new_transaction", Title = "B", Body = "body" }, CancellationToken.None);

        Assert.NotEqual(Guid.Empty, a.Id);
        Assert.False(a.IsRead);
        Assert.Equal(2, (await _repo.ListAsync(user, null, 10, CancellationToken.None)).Count);
        Assert.Equal(["A"], (await _repo.ListAsync(user, profile, 10, CancellationToken.None)).Select(n => n.Title));
        Assert.Single(await _repo.ListAsync(user, null, 1, CancellationToken.None));
        Assert.Equal(2, await _repo.GetUnreadCountAsync(user, CancellationToken.None));

        await _repo.MarkReadAsync(user, [a.Id], CancellationToken.None);
        Assert.Equal(1, await _repo.GetUnreadCountAsync(user, CancellationToken.None));
        await _repo.MarkReadAsync(user, [], CancellationToken.None);
        Assert.Equal(0, await _repo.GetUnreadCountAsync(user, CancellationToken.None));
    }

    [Fact]
    public async Task UpsertSubscription_UpdatesInPlace_ForANullCategory_AndDeleteIsOwnerScoped()
    {
        var user = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(user);
        AlertSubscription Sub(string channel, decimal? pct) => new()
        {
            UserId = user, BudgetProfileId = profile, AlertType = "spending_threshold", Channel = channel, ThresholdPct = pct, NotifyAllMembers = true,
        };

        var first = await _repo.UpsertSubscriptionAsync(Sub("in_app", 80m), CancellationToken.None);
        var second = await _repo.UpsertSubscriptionAsync(Sub("email", 90m), CancellationToken.None);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal("email", second.Channel);
        Assert.Equal(90m, second.ThresholdPct);
        Assert.Single(await _repo.ListSubscriptionsAsync(user, profile, CancellationToken.None));
        Assert.Single(await _repo.GetBudgetSubscribersAsync(profile, "spending_threshold", CancellationToken.None));

        await _repo.DeleteSubscriptionAsync(first.Id, Guid.NewGuid(), CancellationToken.None);
        Assert.Single(await _repo.ListSubscriptionsAsync(user, profile, CancellationToken.None));
        await _repo.DeleteSubscriptionAsync(first.Id, user, CancellationToken.None);
        Assert.Empty(await _repo.ListSubscriptionsAsync(user, profile, CancellationToken.None));
    }

    [Fact]
    public async Task UpsertDeviceToken_MovesTheTokenToTheLatestUser()
    {
        var first = await db.SeedUserAsync();
        var second = await db.SeedUserAsync();
        var token = $"t-{Guid.NewGuid():N}";

        var created = await _repo.UpsertDeviceTokenAsync(first, "ios", token, CancellationToken.None);
        var moved = await _repo.UpsertDeviceTokenAsync(second, "ios", token, CancellationToken.None);

        Assert.Equal(created.Id, moved.Id);
        Assert.Empty(await _repo.ListDeviceTokensForUserAsync(first, CancellationToken.None));
        Assert.Equal(token, Assert.Single(await _repo.ListDeviceTokensForUserAsync(second, CancellationToken.None)).Token);
    }
}

[Collection(PostgresCollection.Name)]
public sealed class UserRepositoryTests(PostgresFixture db)
{
    private readonly UserRepository _repo = new(db.DataSource);

    private Task<User> NewUserAsync(string? password = "hash") =>
        _repo.CreateAsync(new User { Email = $"{Guid.NewGuid():N}@example.com", HashedPassword = password, FirstName = "Ada", Language = "es", Attested = false }, CancellationToken.None);

    [Fact]
    public async Task Create_ReturnsDbDefaults_AndRoundTripsTheFieldsWeSet()
    {
        var user = await NewUserAsync();

        Assert.NotEqual(Guid.Empty, user.Id);
        Assert.NotEqual(default, user.CreatedAt);
        Assert.Equal("es", user.Language);
        Assert.Equal("USD", user.Currency);
        Assert.Equal("free", user.Plan);
        Assert.Equal("standard", user.AccountType);
        Assert.False(user.Attested);
        Assert.True(user.IsActive);
        Assert.Equal(user.Id, (await _repo.GetByEmailAsync(user.Email, CancellationToken.None)).Id);
        Assert.Equal("hash", (await _repo.GetByIdAsync(user.Id, CancellationToken.None)).HashedPassword);
    }

    [Fact]
    public async Task PasswordReset_CodeIsStored_ThrottledAndCountedPerGuess()
    {
        var user = await NewUserAsync();
        var now = DateTime.UtcNow;
        var ct = CancellationToken.None;

        Assert.True(await _repo.SetPasswordResetCodeAsync(user.Id, "h1", now.AddMinutes(10), now, now.AddSeconds(-60), ct));
        // A second code inside the cooldown is refused and leaves the first in place.
        Assert.False(await _repo.SetPasswordResetCodeAsync(user.Id, "h2", now.AddMinutes(10), now, now.AddSeconds(-60), ct));
        Assert.Equal("h1", await _repo.TakePasswordResetAttemptAsync(user.Id, now, 2, ct));
        Assert.Equal("h1", await _repo.TakePasswordResetAttemptAsync(user.Id, now, 2, ct));
        // The third guess is over the limit, even with the right code.
        Assert.Null(await _repo.TakePasswordResetAttemptAsync(user.Id, now, 2, ct));
        // Past the cooldown a fresh code replaces it and resets the count.
        Assert.True(await _repo.SetPasswordResetCodeAsync(user.Id, "h3", now.AddMinutes(10), now.AddMinutes(2), now.AddMinutes(1), ct));
        Assert.Equal("h3", await _repo.TakePasswordResetAttemptAsync(user.Id, now, 2, ct));
    }

    [Fact]
    public async Task LoginAttempts_CountInTheWindow_ResetAfterItAndOnClear()
    {
        var user = await NewUserAsync();
        var window = TimeSpan.FromMinutes(15);
        var now = DateTime.UtcNow;
        var ct = CancellationToken.None;

        Assert.Equal(1, await _repo.TakeLoginAttemptAsync(user.Id, now, window, ct));
        Assert.Equal(2, await _repo.TakeLoginAttemptAsync(user.Id, now.AddMinutes(5), window, ct));
        Assert.Equal(3, await _repo.TakeLoginAttemptAsync(user.Id, now.AddMinutes(14), window, ct));
        // The window opened at the first attempt, so a new one starts 15 minutes after it.
        Assert.Equal(1, await _repo.TakeLoginAttemptAsync(user.Id, now.AddMinutes(16), window, ct));

        await _repo.ClearLoginAttemptsAsync(user.Id, ct);
        Assert.Equal(1, await _repo.TakeLoginAttemptAsync(user.Id, now.AddMinutes(17), window, ct));
        Assert.Equal(0, await _repo.TakeLoginAttemptAsync(Guid.NewGuid(), now, window, ct));
    }

    [Fact]
    public async Task PasswordReset_ExpiredOrAbsentCode_GivesNothing()
    {
        var user = await NewUserAsync();
        var now = DateTime.UtcNow;
        Assert.Null(await _repo.TakePasswordResetAttemptAsync(user.Id, now, 5, CancellationToken.None));

        await _repo.SetPasswordResetCodeAsync(user.Id, "h", now.AddMinutes(-1), now.AddMinutes(-11), now.AddDays(-1), CancellationToken.None);
        Assert.Null(await _repo.TakePasswordResetAttemptAsync(user.Id, now, 5, CancellationToken.None));
    }

    [Fact]
    public async Task PasswordReset_Complete_SetsPassword_ClearsCode_MarksVerified()
    {
        var user = await NewUserAsync();
        var now = DateTime.UtcNow;
        var ct = CancellationToken.None;
        await _repo.SetPasswordResetCodeAsync(user.Id, "h", now.AddMinutes(10), now, now.AddSeconds(-60), ct);

        await _repo.CompletePasswordResetAsync(user.Id, "new-hash", ct);

        var after = await _repo.GetByIdAsync(user.Id, ct);
        Assert.Equal("new-hash", after.HashedPassword);
        Assert.True(after.IsVerified);
        Assert.Null(await _repo.TakePasswordResetAttemptAsync(user.Id, now, 5, ct));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.CompletePasswordResetAsync(Guid.NewGuid(), "x", ct));
    }

    [Fact]
    public async Task Update_PasswordAndEmail_AndVerification()
    {
        var user = await NewUserAsync();
        await _repo.MarkVerifiedAsync(user.Id, CancellationToken.None);
        Assert.True((await _repo.GetByIdAsync(user.Id, CancellationToken.None)).IsVerified);

        var updated = await _repo.UpdateAsync(user.Id, "Grace", "Hopper", null, "NY", "single", 4, "en", "USD", CancellationToken.None);
        Assert.Equal(("Grace", "Hopper", "NY", 4), (updated.FirstName, updated.LastName, updated.StateCode, updated.TaxPaymentFrequency));

        var moved = await _repo.UpdateEmailAsync(user.Id, $"{Guid.NewGuid():N}@example.com", CancellationToken.None);
        Assert.False(moved.IsVerified);

        await _repo.UpdatePasswordAsync(user.Id, "new", CancellationToken.None);
        Assert.Equal("new", (await _repo.GetByIdAsync(user.Id, CancellationToken.None)).HashedPassword);
        await _repo.ClearPasswordAsync(user.Id, CancellationToken.None);
        Assert.Null((await _repo.GetByIdAsync(user.Id, CancellationToken.None)).HashedPassword);
    }

    [Fact]
    public async Task VerificationToken_RoundTrips_AndIsClearedOnVerify()
    {
        var user = await NewUserAsync();
        var token = Guid.NewGuid();

        var withToken = await _repo.SetEmailVerificationTokenAsync(user.Id, token, DateTime.UtcNow.AddMinutes(10), DateTime.UtcNow, CancellationToken.None);
        Assert.Equal(token, withToken.EmailVerificationToken);
        Assert.Equal(user.Id, (await _repo.GetByVerificationTokenAsync(token, CancellationToken.None)).Id);

        await _repo.MarkVerifiedAsync(user.Id, CancellationToken.None);
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetByVerificationTokenAsync(token, CancellationToken.None));
    }

    [Fact]
    public async Task SoftDelete_DisablesTheAccountForThirtyDays()
    {
        var user = await NewUserAsync();

        await _repo.SoftDeleteAsync(user.Id, CancellationToken.None);

        var after = await _repo.GetByIdAsync(user.Id, CancellationToken.None);
        Assert.Equal("disabled", after.Status);
        Assert.False(after.IsActive);
        Assert.InRange(after.ActiveUntil!.Value, DateTime.UtcNow.AddDays(29), DateTime.UtcNow.AddDays(31));
    }

    [Fact]
    public async Task RecordActivity_IsThrottled_ButLoginAlwaysWrites()
    {
        var user = await NewUserAsync();
        var t0 = DateTimeOffset.UtcNow.AddHours(-3);

        await _repo.RecordLoginAsync(user.Id, t0, CancellationToken.None);
        var loggedIn = await _repo.GetByIdAsync(user.Id, CancellationToken.None);
        Assert.Equal(t0.ToUnixTimeMilliseconds(), loggedIn.LastLoggedInAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(t0.ToUnixTimeMilliseconds(), loggedIn.LastActiveAt!.Value.ToUnixTimeMilliseconds());

        await _repo.RecordActivityAsync(user.Id, t0.AddMinutes(10), TimeSpan.FromHours(1), CancellationToken.None);
        Assert.Equal(t0.ToUnixTimeMilliseconds(), (await _repo.GetByIdAsync(user.Id, CancellationToken.None)).LastActiveAt!.Value.ToUnixTimeMilliseconds());

        await _repo.RecordActivityAsync(user.Id, t0.AddHours(2), TimeSpan.FromHours(1), CancellationToken.None);
        Assert.Equal(t0.AddHours(2).ToUnixTimeMilliseconds(), (await _repo.GetByIdAsync(user.Id, CancellationToken.None)).LastActiveAt!.Value.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task OAuthAccounts_CreateLookupUpdateAndList()
    {
        var user = await NewUserAsync(null);
        var accountId = Guid.NewGuid().ToString("N");

        var created = await _repo.CreateOAuthAccountAsync(new OAuthAccount { UserId = user.Id, OauthName = "apple", AccountId = accountId, AccountEmail = "a@example.com" }, CancellationToken.None);
        await _repo.CreateOAuthAccountAsync(new OAuthAccount { UserId = user.Id, OauthName = "google", AccountId = accountId, AccountEmail = "a@example.com" }, CancellationToken.None);
        await _repo.UpdateOAuthAccountRefreshTokenAsync(created.Id, "enc", CancellationToken.None);

        Assert.Equal("enc", (await _repo.GetOAuthAccountAsync("apple", accountId, CancellationToken.None)).RefreshToken);
        Assert.Equal(["apple", "google"], (await _repo.ListOAuthAccountsByUserAsync(user.Id, CancellationToken.None)).Select(o => o.OauthName));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetOAuthAccountAsync("apple", "nope", CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdateOAuthAccountRefreshTokenAsync(Guid.NewGuid(), null, CancellationToken.None));
    }

    [Fact]
    public async Task MissingUser_ThrowsNotFound_OnEveryWriteThatReturnsOrExpectsARow()
    {
        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetByIdAsync(id, CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdatePasswordAsync(id, "x", CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.SoftDeleteAsync(id, CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.MarkVerifiedAsync(id, CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.UpdateEmailAsync(id, "x@example.com", CancellationToken.None));
    }
}

[Collection(PostgresCollection.Name)]
public sealed class PlaidItemRepositoryTests(PostgresFixture db)
{
    private readonly PlaidItemRepository _repo = new(db.DataSource);

    private async Task<PlaidItem> NewItemAsync(Guid user, Guid profile, string? institution = "ins_1") =>
        await _repo.CreateAsync(new PlaidItem
        {
            UserId = user, BudgetProfileId = profile, AccessToken = "enc-token", ItemId = $"item-{Guid.NewGuid():N}",
            InstitutionId = institution, InstitutionName = "Test Bank",
        }, CancellationToken.None);

    [Fact]
    public async Task Create_And_Lookups()
    {
        var user = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(user);
        var item = await NewItemAsync(user, profile);

        Assert.Equal("active", item.Status);
        Assert.NotEqual(default, item.CreatedAt);
        Assert.Equal(item.Id, (await _repo.GetByIdAsync(item.Id, CancellationToken.None)).Id);
        Assert.Equal(item.Id, (await _repo.GetByItemIdAsync(item.ItemId, CancellationToken.None))!.Id);
        Assert.Null(await _repo.GetByItemIdAsync("missing", CancellationToken.None));
        Assert.Single(await _repo.ListByUserIdAsync(user, CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => _repo.GetByIdAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task Disconnected_IsFinal_ForStatusUpdates()
    {
        var user = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(user);
        var item = await NewItemAsync(user, profile);

        Assert.Equal("error", (await _repo.UpdateStatusAsync(item.Id, "error", CancellationToken.None)).Status);
        await _repo.MarkDisconnectedAsync(item.Id, "user", DateTimeOffset.UtcNow, CancellationToken.None);
        var after = await _repo.UpdateStatusAsync(item.Id, "error", CancellationToken.None);

        Assert.Equal("disconnected", after.Status);
        Assert.Equal("user", after.DisconnectReason);
        Assert.Empty(await _repo.ListNonDisconnectedAsync(CancellationToken.None) is var l ? l.Where(i => i.Id == item.Id) : []);
    }

    [Fact]
    public async Task ResetCursor_And_UpdateSync_MoveTheSyncState()
    {
        var user = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(user);
        await db.SeedPeriodAsync(profile);
        var item = await NewItemAsync(user, profile);

        var synced = await _repo.UpdateSyncAsync(item.Id, "cursor-1", CancellationToken.None);
        Assert.Equal("cursor-1", synced.Cursor);
        Assert.NotNull(synced.LastSyncedAt);
        Assert.DoesNotContain(await _repo.ListActiveForSyncAsync(CancellationToken.None), i => i.Id == item.Id);
        Assert.Single(await _repo.ListActiveForProfileSyncAsync(profile, CancellationToken.None));

        var reset = await _repo.ResetCursorAsync(item.Id, CancellationToken.None);
        Assert.Null(reset.Cursor);
        Assert.Null(reset.LastSyncedAt);
        Assert.NotNull(reset.LastManualResyncAt);
        Assert.Contains(await _repo.ListActiveForSyncAsync(CancellationToken.None), i => i.Id == item.Id);
    }

    [Fact]
    public async Task ListActiveWithOwner_NamesTheOwner_AndKeepsRecentInactivityUnlessReplaced()
    {
        var owner = await db.ScalarAsync<Guid>("insert into users (email, first_name, last_name, plan) values ('named-owner@example.com', 'Ada', 'Lovelace', 'pro') returning id");
        var nameless = await db.SeedUserAsync("nameless-owner@example.com");
        var profile = await db.SeedProfileAsync(owner);
        var live = await NewItemAsync(owner, profile, "ins_live");
        var byEmail = await NewItemAsync(nameless, profile, "ins_email");
        var stale = await NewItemAsync(owner, profile, "ins_old");
        var replaced = await NewItemAsync(owner, profile, "ins_swapped");
        await NewItemAsync(owner, profile, "ins_swapped");
        var since = DateTimeOffset.UtcNow.AddDays(-1);
        await _repo.MarkDisconnectedAsync(stale.Id, "inactivity", DateTimeOffset.UtcNow, CancellationToken.None);
        await _repo.MarkDisconnectedAsync(replaced.Id, "inactivity", DateTimeOffset.UtcNow, CancellationToken.None);

        var withoutHistory = await _repo.ListActiveWithOwnerByBudgetProfileAsync(profile, CancellationToken.None);
        Assert.DoesNotContain(withoutHistory, r => r.Item.Id == stale.Id);

        var withHistory = await _repo.ListActiveWithOwnerByBudgetProfileAsync(profile, CancellationToken.None, since);
        Assert.Contains(withHistory, r => r.Item.Id == stale.Id);
        Assert.DoesNotContain(withHistory, r => r.Item.Id == replaced.Id);
        var liveRow = withHistory.Single(r => r.Item.Id == live.Id);
        Assert.Equal(("Ada Lovelace", "pro"), (liveRow.OwnerName, liveRow.OwnerPlan));
        Assert.Equal("nameless-owner@example.com", withHistory.Single(r => r.Item.Id == byEmail.Id).OwnerName);
    }

    [Fact]
    public async Task InactivityCheck_And_Notice_AndUnsyncable()
    {
        var owner = await db.SeedUserAsync();
        var member = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(owner);
        await db.ScalarAsync<int>($"insert into budget_to_profile_mapping (budget_profile_id, user_name, user_id) values ('{profile}', 'M', '{member}') returning id");
        var item = await NewItemAsync(owner, profile);

        var candidates = await _repo.ListForInactivityCheckAsync(CancellationToken.None);
        Assert.Equal(owner, candidates.Single(c => c.Item.Id == item.Id).Owner.Id);

        await _repo.SetInactivityNoticeAsync(item.Id, 2, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(2, (await _repo.GetByIdAsync(item.Id, CancellationToken.None)).InactivityNoticeStage);

        var unsyncable = await _repo.ListUnsyncableForUserAsync(member, CancellationToken.None);
        var row = Assert.Single(unsyncable);
        Assert.Equal((profile, owner, 1), (row.BudgetProfileId, row.MemberUserId, row.ConnectionCount));
        Assert.Empty(await _repo.ListUnsyncableForUserAsync(await db.SeedUserAsync(), CancellationToken.None));
    }

    [Fact]
    public async Task AccountsAndHistoryStart_ListLiveItemsOfTheBudget_Only()
    {
        var owner = await db.SeedUserAsync();
        var profile = await db.SeedProfileAsync(owner);
        var period = await db.SeedPeriodAsync(profile);
        var item = await NewItemAsync(owner, profile, "ins_a");
        var gone = await NewItemAsync(owner, profile, "ins_b");
        var elsewhere = await NewItemAsync(owner, await db.SeedProfileAsync(owner), "ins_c");
        var bare = await NewItemAsync(owner, profile, "ins_d");
        async Task<Guid> Method(Guid itemId, string name, bool active = true) => await db.ScalarAsync<Guid>(
            $"insert into payment_methods (name, user_id, plaid_item_id, is_active) values ('{name}', '{owner}', '{itemId}', {active}) returning id");
        var checking = await Method(item.Id, "Checking ···1111");
        await Method(item.Id, "Old card ···2222", active: false);
        await Method(gone.Id, "Savings ···3333");
        await Method(elsewhere.Id, "Other ···4444");
        await Method(bare.Id, "Card ···5555");
        await _repo.MarkDisconnectedAsync(gone.Id, "user", DateTimeOffset.UtcNow, CancellationToken.None);
        async Task Imported(Guid pm, string date, string? plaidId) => await db.ExecuteAsync(
            $"insert into transaction (name, amount, budget_period_id, payment_method_id, date, plaid_transaction_id) values ('t', 1, '{period}', '{pm}', '{date}', {(plaidId is null ? "null" : $"'{plaidId}-{Guid.NewGuid():N}'")})");
        await Imported(checking, "2026-08-20", "p");
        await Imported(checking, "2026-07-03", "p");
        await Imported(checking, "2026-01-01", null);

        var accounts = await _repo.ListAccountsByBudgetProfileAsync(profile, CancellationToken.None);
        var history = await _repo.ListHistoryStartByBudgetProfileAsync(profile, CancellationToken.None);

        Assert.Equal(["Card ···5555", "Checking ···1111"], accounts.Select(a => a.Name));
        Assert.Equal(checking, accounts.Single(a => a.PlaidItemId == item.Id).PaymentMethodId);
        var start = Assert.Single(history);
        Assert.Equal((item.Id, new DateOnly(2026, 7, 3)), (start.PlaidItemId, start.EarliestDate));
    }
}
