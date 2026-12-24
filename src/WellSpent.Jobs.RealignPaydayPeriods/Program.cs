using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WellSpent.Application;
using WellSpent.Application.Budgets;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure;
using WellSpent.Infrastructure.Configuration;
using Npgsql;

// Manual ops tool — not deployed. Re-checks every paydays budget's latest period boundary against
// its real paychecks and pulls a late-found earlier one back, through the same code path the live
// trigger uses. Prints the plan by default; --apply performs it, one database transaction per
// budget that is rolled back if any transaction would be lost or changed.
//
//   dotnet run --project src/WellSpent.Jobs.RealignPaydayPeriods -- [--profile=<guid>] [--apply]
//   ... -- --pair-transfers --profile=<guid> [--apply]   marks matching transfer legs between own accounts as own_transfer (flow only)
//   ... -- --audit-boundaries [--profile=<guid>] [--apply]   every period boundary against its real paychecks; --apply moves the wrong ones (nothing lost, per-budget rollback)
//   ... -- --audit-posted-dates [--profile=<guid>] [--apply]   re-reads each bank connection's history from Plaid (read-only) and lists paychecks, transfers and card payments whose stored date is the authorized day rather than the posted day; --apply corrects them
//   ... -- --audit-late-matches [--profile=<guid>] [--apply]   finds bank payments confirmed against an EARLIER period's bill while their own period has no bill for it; --apply re-points each to a paid bill in its own period and returns the old one to unpaid (or deletes it when it was a duplicate)
//   ... -- --audit-missing-imports [--profile=<guid>] [--apply]   reads each bank connection's full history from Plaid and lists what the app never imported (e.g. what the pre-2026-07-23 importer filtered out); --apply inserts those rows as sync would, with no bill matching or alerts
//   ... -- --suggest-transfers [--profile=<guid>] [--apply]   offers transfer suggestions for existing history (pairs and groups); --apply stores them and sends one batch notification; no transaction is changed
//   ... -- --remove-reimported --profile=<guid> --since=<UTC time of the reconnect, e.g. 2026-12-05T02:05:00Z> [--apply]   after a bank was disconnected and linked again, finds transactions imported a second time under new ids (same account, date, amount, name and flow as an older row) and removes only the newer copy; the older row keeps its matches and edits
//   ... -- --audit-deleted-accounts   read-only: lists deleted accounts whose 30-day grace period is over and what each still holds; nothing is purged (no --apply exists, #161)
//   ... -- --fill-missing-bills [--only=<bill name>] [--profile=<guid>] [--apply]   creates monthly bills a long period was owed but never got
var apply = args.Contains("--apply");
var fillMissing = args.Contains("--fill-missing-bills");
var pairTransfers = args.Contains("--pair-transfers");
var onlyBill = args.FirstOrDefault(a => a.StartsWith("--only=", StringComparison.Ordinal))?["--only=".Length..];
var only = args.FirstOrDefault(a => a.StartsWith("--profile=", StringComparison.Ordinal))?["--profile=".Length..];

var config = AppConfig.Load();
var services = new ServiceCollection();
services.AddLogging(b => b.AddConsole());
services.AddInfrastructure(config, applicationName: $"wellspent-realign-periods-{config.Env}");
services.AddApplication();
services.Configure<AuthOptions>(o =>
{
    o.FrontendUrl = config.FrontendUrl;
    o.ResendFromEmail = config.ResendFromEmail;
    o.EncryptionKey = config.EncryptionKey;
});
await using var provider = services.BuildServiceProvider();
var dataSource = provider.GetRequiredService<NpgsqlDataSource>();
var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("RealignPaydayPeriods");

if (args.Contains("--audit-deleted-accounts"))
{
    if (apply)
    {
        Console.WriteLine("--audit-deleted-accounts is read-only; there is no purge. Remove --apply.");
        return 1;
    }
    await using var conn = await dataSource.OpenConnectionAsync();
    var expired = (await conn.QueryAsync(
        "select u.id, u.active_until, " +
        "(select count(*) from budget_profile b where b.user_id = u.id) as budgets, " +
        "(select count(*) from plaid_item p where p.user_id = u.id and p.status <> 'disconnected') as active_plaid_items " +
        "from users u where u.status = 'disabled' and u.active_until < now() order by u.active_until")).AsList();
    Console.WriteLine($"mode=DRY RUN deleted_accounts_past_grace={expired.Count}");
    foreach (var row in expired)
    {
        logger.LogInformation("audit-deleted-accounts user_id={UserId} grace_ended={GraceEnded} budgets={Budgets} active_plaid_items={PlaidItems}", (Guid)row.id, (DateTime?)row.active_until, (long)row.budgets, (long)row.active_plaid_items);
    }
    return 0;
}

List<Guid> profileIds;
await using (var listScope = provider.CreateAsyncScope())
    profileIds = await listScope.ServiceProvider.GetRequiredService<IBudgetProfileRepository>().ListPaydaysProfileIdsAsync(CancellationToken.None);
if (only is not null) profileIds = profileIds.Where(id => id.ToString() == only).ToList();

Console.WriteLine($"mode={(apply ? "APPLY" : "DRY RUN")} paydays_profiles={profileIds.Count}");
var failed = 0;

if (args.Contains("--suggest-transfers"))
{
    List<Guid> allProfileIds;
    await using (var conn = await dataSource.OpenConnectionAsync())
        allProfileIds = (await conn.QueryAsync<Guid>("select id from budget_profile")).AsList();
    if (only is not null) allProfileIds = allProfileIds.Where(id => id.ToString() == only).ToList();

    foreach (var profileId in allProfileIds)
    {
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        try
        {
            var rows = await sp.GetRequiredService<ITransferSuggestionRepository>().ListUnsuggestedTransfersAsync(profileId, CancellationToken.None);
            var drafts = WellSpent.Application.TransferSuggestions.TransferSuggestionDetector.Detect(rows);
            if (drafts.Count == 0) continue;
            var byId = rows.ToDictionary(r => r.Id);

            Console.WriteLine($"{profileId}: {drafts.Count} suggestion(s) from {rows.Count} unsuggested transfers");
            foreach (var d in drafts)
            {
                var items = d.TransactionIds.Select(id => byId[id]).ToList();
                Console.WriteLine($"    {d.Kind,-5} {d.Direction ?? "-",-3} rows={items.Count,-3} total={items.Sum(t => Math.Abs(t.Amount)),10} {items.Min(t => t.Date):yyyy-MM-dd}..{items.Max(t => t.Date):yyyy-MM-dd}  {d.Description}");
            }
            if (!apply) { Console.WriteLine("  (dry run: nothing written)"); continue; }

            var created = await sp.GetRequiredService<WellSpent.Application.TransferSuggestions.TransferSuggestionService>().DetectAsync(profileId, CancellationToken.None);
            await sp.GetRequiredService<WellSpent.Application.Notifications.NotificationDispatcher>().HandleTransferSuggestionsAsync(profileId, created, CancellationToken.None);
            Console.WriteLine($"{profileId}: stored {created} suggestion(s) and notified");
        }
        catch (Exception ex)
        {
            failed++;
            logger.LogError(ex, "transfer_suggestions.backfill_failed profile_id={ProfileId}", profileId);
            Console.Error.WriteLine($"{profileId}: failed, nothing written");
        }
    }
    return failed == 0 ? 0 : 1;
}

if (args.Contains("--remove-reimported"))
{
    var sinceArg = args.FirstOrDefault(a => a.StartsWith("--since=", StringComparison.Ordinal))?["--since=".Length..];
    if (only is null || sinceArg is null || !DateTimeOffset.TryParse(sinceArg, out var since))
    {
        Console.Error.WriteLine("--remove-reimported needs --profile=<guid> and --since=<UTC time of the reconnect>");
        return 2;
    }

    var profile = Guid.Parse(only);
    try
    {
        // Transactions carry no creation time, so insert order (xmin) is the marker: everything inserted from the
        // first row behind a review created after the reconnect onward belongs to the new import.
        await using var queryConn = await dataSource.OpenConnectionAsync();
        var copies = (await queryConn.QueryAsync<ReimportedCopy>(@"
            with m as (
              select min(t.xmin::text::bigint) as s from transaction t
              join transaction_review r on r.transaction_id = t.id join budget_period bp on bp.id = r.budget_period_id
              where bp.budget_profile_id = @profile and r.created_at >= @since),
            x as (
              select t.id, t.payment_method_id as pm, t.date, t.amount, t.name, t.flow, t.xmin::text::bigint as x
              from transaction t join budget_period bp on bp.id = t.budget_period_id
              where bp.budget_profile_id = @profile and t.plaid_transaction_id is not null),
            g as (
              select pm, date, amount, name, flow, count(*) filter (where x < (select s from m)) as old_n
              from x group by pm, date, amount, name, flow),
            c as (
              select x.id, x.date, x.amount, x.name, x.pm, g.old_n,
                     row_number() over (partition by x.pm, x.date, x.amount, x.name, x.flow order by x.x) as rn
              from x join g on g.pm is not distinct from x.pm and g.date = x.date and g.amount = x.amount and g.name = x.name and g.flow = x.flow
              where x.x >= (select s from m) and g.old_n >= 1)
            select c.id as ""Id"", c.date as ""Date"", c.amount as ""Amount"", left(c.name, 30) as ""Name"", left(coalesce(p.name, ''), 20) as ""Account""
            from c left join payment_methods p on p.id = c.pm where c.rn <= c.old_n order by c.date, c.name", new { profile, since })).AsList();

        Console.WriteLine($"{only}: {copies.Count} re-imported copies (newer rows with an older twin)");
        foreach (var byAccount in copies.GroupBy(c => c.Account))
            Console.WriteLine($"    {byAccount.Key,-22} {byAccount.Count(),4} rows  {byAccount.Min(c => c.Date):yyyy-MM-dd}..{byAccount.Max(c => c.Date):yyyy-MM-dd}  net {byAccount.Sum(c => c.Amount)}");
        foreach (var c in copies.Take(15))
            Console.WriteLine($"      {c.Date:yyyy-MM-dd} {c.Amount,10} {c.Account,-20} {c.Name}");
        if (copies.Count > 15) Console.WriteLine($"      ... and {copies.Count - 15} more");
        if (!apply || copies.Count == 0) { Console.WriteLine("  (dry run: nothing written)"); return 0; }

        var ids = copies.Select(c => c.Id).ToList();
        var before = await TransactionCount.OfAsync(dataSource, profile);
        await using var dbTx = UnitOfWork.Begin();
        int deleted;
        await using (var deleteConn = await dataSource.OpenConnectionAsync())
            deleted = await deleteConn.ExecuteAsync("delete from transaction where id = any(@ids)", new { ids = ids.ToArray() });
        var after = await TransactionCount.OfAsync(dataSource, profile);
        // Only the listed copies may go: nothing else in the budget may change.
        if (deleted != ids.Count || after != before - ids.Count)
        {
            await dbTx.RollbackAsync();
            Console.Error.WriteLine($"ROLLED BACK: expected {before - ids.Count} rows, found {after}; deleted {deleted} of {ids.Count}");
            return 1;
        }
        await dbTx.CommitAsync();
        logger.LogInformation("reimported.removed profile_id={ProfileId} rows={Rows}", only, deleted);
        Console.WriteLine($"committed: {deleted} copies removed; {before} -> {after} transactions");
        return 0;
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "reimported.failed profile_id={ProfileId}", only);
        Console.Error.WriteLine("failed, nothing written");
        return 1;
    }
}

if (args.Contains("--audit-late-matches"))
{
    foreach (var profileId in profileIds)
    {
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var profiles = sp.GetRequiredService<IBudgetProfileRepository>();
        var transactions = sp.GetRequiredService<ITransactionRepository>();
        try
        {
            var periods = (await profiles.ListPeriodsAsync(profileId, CancellationToken.None)).ToDictionary(p => p.Id);
            var byId = new Dictionary<Guid, Transaction>();
            foreach (var p in periods.Values)
                foreach (var t in await transactions.ListTransactionsAsync(p.Id, null, null, null, CancellationToken.None) ?? [])
                    byId[t.Id] = t;
            var importIds = byId.Keys.ToList();
            List<ReviewRef> reviews;
            await using (var reviewConn = await dataSource.OpenConnectionAsync())
                reviews = (await reviewConn.QueryAsync<ReviewRef>(
                    "select id as Id, transaction_id as TransactionId, matched_transaction_id as MatchedTransactionId from transaction_review where status = 'confirmed' and transaction_id = any(@importIds)",
                    new { importIds = importIds.ToArray() })).AsList();

            var cases = new List<(ReviewRef Review, Transaction Import, Transaction Bill, bool DuplicateBill)>();
            foreach (var r in reviews)
            {
                if (!byId.TryGetValue(r.TransactionId, out var import) || !byId.TryGetValue(r.MatchedTransactionId, out var bill)) continue;
                if (bill.FixedExpenseId is not { } templateId || import.BudgetPeriodId is not { } importPeriodId || bill.BudgetPeriodId is not { } billPeriodId) continue;
                if (periods[billPeriodId].StartDate >= periods[importPeriodId].StartDate) continue; // paid early, or the same period: fine
                // A long period can hold two due dates of one bill, so "has a bill" means one near the payment, not anywhere in the period.
                if (byId.Values.Any(t => t.FixedExpenseId == templateId && t.BudgetPeriodId == importPeriodId
                        && t.Date is { } nearDate && import.Date is { } importDate && Math.Abs(nearDate.DayNumber - importDate.DayNumber) <= 10)) continue;
                // A true duplicate is another PAID instance of the same bill in that period for about the same amount and day.
                var duplicate = byId.Values.Any(t => t.Id != bill.Id && t.FixedExpenseId == templateId && t.BudgetPeriodId == billPeriodId && t.IsPaid
                    && t.Date is { } td && bill.Date is { } bd && Math.Abs(td.DayNumber - bd.DayNumber) <= 10
                    && Math.Abs(t.Amount - bill.Amount) <= Math.Abs(bill.Amount) * 0.01m);
                cases.Add((r, import, bill, duplicate));
            }

            Console.WriteLine($"{profileId}: {cases.Count} late match(es)");
            foreach (var c in cases.OrderBy(c => c.Import.Date))
                Console.WriteLine($"    payment {c.Import.Date:yyyy-MM-dd} {c.Import.Amount,9} {c.Import.Name?[..Math.Min(c.Import.Name.Length, 24)]}  matched bill {c.Bill.Date:yyyy-MM-dd} (period {periods[c.Bill.BudgetPeriodId!.Value].StartDate:MM-dd}) {c.Bill.Amount,9}"
                    + $"  ->  new paid bill in period {periods[c.Import.BudgetPeriodId!.Value].StartDate:MM-dd}; old bill {(c.DuplicateBill ? "DELETED (duplicate of a paid one)" : "back to unpaid")}");
            if (!apply || cases.Count == 0) continue;

            var (countBefore, sumBefore) = (byId.Count, byId.Values.Sum(t => t.Amount));
            await using var dbTx = UnitOfWork.Begin();
            var created = 0; var deleted = 0; var unpaid = 0;
            foreach (var c in cases)
            {
                var fresh = await transactions.CreateTransactionAsync(new Transaction
                {
                    Name = c.Bill.Name, Amount = c.Import.Amount, PlannedAmount = c.Bill.PlannedAmount, Date = c.Import.Date,
                    BudgetPeriodId = c.Import.BudgetPeriodId, CategoryId = c.Bill.CategoryId, PaymentMethodId = c.Bill.PaymentMethodId,
                    TransactionTypeId = 1, FixedExpenseId = c.Bill.FixedExpenseId, Flow = c.Bill.Flow, IsPaid = true, PaidDate = c.Import.Date,
                }, CancellationToken.None);
                created++;
                // Before the old bill goes: its delete would cascade this review away.
                await using (var repointConn = await dataSource.OpenConnectionAsync())
                    await repointConn.ExecuteAsync("update transaction_review set matched_transaction_id = @matchedId where id = @id", new { matchedId = fresh.Id, id = c.Review.Id });
                if (c.DuplicateBill) { await transactions.DeleteTransactionAsync(c.Bill.Id, c.Bill.BudgetPeriodId, CancellationToken.None); deleted++; }
                else { await transactions.UnmarkTransactionAsPaidAsync(c.Bill.Id, c.Bill.BudgetPeriodId!.Value, CancellationToken.None); unpaid++; }
                logger.LogInformation("late_match.repaired profile_id={ProfileId} import_id={ImportId} old_bill_id={OldBillId} new_bill_id={NewBillId} old_bill={Action}",
                    profileId, c.Import.Id, c.Bill.Id, fresh.Id, c.DuplicateBill ? "deleted" : "unpaid");
            }

            // Nothing may vanish except the duplicates this run deleted; every other pre-existing row keeps its id.
            var after = new Dictionary<Guid, Transaction>();
            foreach (var p in periods.Values)
                foreach (var t in await transactions.ListTransactionsAsync(p.Id, null, null, null, CancellationToken.None) ?? []) after[t.Id] = t;
            var lost = byId.Keys.Count(id => !after.ContainsKey(id));
            if (lost != deleted || after.Count != countBefore + created - deleted)
            {
                await dbTx.RollbackAsync();
                failed++;
                Console.Error.WriteLine($"{profileId}: ROLLED BACK — expected {countBefore + created - deleted} rows, found {after.Count}; lost {lost}, deleted {deleted}");
                continue;
            }
            await dbTx.CommitAsync();
            Console.WriteLine($"{profileId}: committed — {created} paid bill(s) created, {unpaid} old bill(s) back to unpaid, {deleted} duplicate(s) deleted; {countBefore} -> {after.Count} transactions");
        }
        catch (Exception ex)
        {
            failed++;
            logger.LogError(ex, "realign.late_matches_profile_failed profile_id={ProfileId}", profileId);
            Console.Error.WriteLine($"{profileId}: failed — nothing written");
        }
    }
    return failed == 0 ? 0 : 1;
}

if (args.Contains("--audit-missing-imports"))
{
    foreach (var profileId in profileIds)
    {
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var profiles = sp.GetRequiredService<IBudgetProfileRepository>();
        var transactions = sp.GetRequiredService<ITransactionRepository>();
        var plaidItems = sp.GetRequiredService<IPlaidItemRepository>();
        var plaid = sp.GetRequiredService<WellSpent.Application.Abstractions.IPlaidClient>();
        var crypto = sp.GetRequiredService<WellSpent.Application.Abstractions.ICryptoService>();
        try
        {
            var periods = (await profiles.ListPeriodsAsync(profileId, CancellationToken.None)).OrderBy(p => p.StartDate).ToList();
            var items = (await plaidItems.ListNonDisconnectedAsync(CancellationToken.None)).Where(i => i.BudgetProfileId == profileId).ToList();
            var categoryIds = await transactions.ListSystemCategoriesAsync(CancellationToken.None);
            Console.WriteLine($"{profileId}: {items.Count} bank connection(s), periods {periods.First().StartDate:yyyy-MM-dd}..{periods.Last().EndDate:yyyy-MM-dd}");
            var existing = new List<Transaction>();
            foreach (var pr in periods) existing.AddRange(await transactions.ListTransactionsAsync(pr.Id, null, null, null, CancellationToken.None) ?? []);

            var candidates = new List<(WellSpent.Application.Abstractions.PlaidImportedTransaction Tx, string? Flow, PaymentMethod Method, BudgetPeriod Period, Guid ItemId)>();
            int known = 0, pendingSkipped = 0, beforeFirst = 0, total = 0, noMethod = 0, noPeriod = 0;
            foreach (var item in items)
            {
                var sync = await plaid.SyncTransactionsAsync(crypto.Decrypt(item.AccessToken, config.EncryptionKey), "", CancellationToken.None);
                foreach (var raw in sync.Added)
                {
                    total++;
                    var flow = WellSpent.Application.Plaid.PlaidFlowMapping.Resolve(raw.Name, raw.PfcPrimary, raw.PfcDetailed);
                    if (WellSpent.Application.Plaid.PlaidFlowMapping.ForImport(raw, flow) is not { } tx) { pendingSkipped++; continue; }
                    if (await transactions.GetTransactionByPlaidIdAsync(tx.PlaidId, CancellationToken.None) is not null
                        || (!string.IsNullOrEmpty(tx.PendingTransactionId) && await transactions.GetTransactionByPlaidIdAsync(tx.PendingTransactionId, CancellationToken.None) is not null))
                    { known++; continue; }
                    if (tx.Date < periods.First().StartDate) { beforeFirst++; continue; }
                    var method = string.IsNullOrEmpty(tx.AccountId) ? null : await transactions.GetPaymentMethodByPlaidAccountIdAsync(tx.AccountId, CancellationToken.None);
                    if (method is null) { noMethod++; continue; }
                    var period = await profiles.GetPeriodByDateAsync(profileId, tx.Date, CancellationToken.None);
                    if (period is null) { noPeriod++; continue; }
                    candidates.Add((tx, flow, method, period, item.Id));
                }
            }

            // A row whose account already holds the same amount within 5 days is probably already there under another Plaid id.
            var claimed = new HashSet<Guid>();
            var toImport = new List<(WellSpent.Application.Abstractions.PlaidImportedTransaction Tx, string? Flow, PaymentMethod Method, BudgetPeriod Period, Guid ItemId)>();
            var twins = 0;
            foreach (var c in candidates.OrderBy(c => c.Tx.Date))
            {
                var twin = existing.FirstOrDefault(e => !claimed.Contains(e.Id) && e.PaymentMethodId == c.Method.Id && e.Date is { } ed
                    && Math.Abs(Math.Abs(e.Amount) - Math.Abs(c.Tx.Amount)) < 0.011m && Math.Abs(ed.DayNumber - c.Tx.Date.DayNumber) <= 5);
                if (twin is not null) { claimed.Add(twin.Id); twins++; } else toImport.Add(c);
            }

            Console.WriteLine($"  Plaid returned {total}: {known} already in the app, {pendingSkipped} pending, {beforeFirst} before the first period, {noMethod} on an unlinked account, {noPeriod} outside every period, {twins} with a twin already");
            Console.WriteLine($"  to import: {toImport.Count}");
            foreach (var g in toImport.GroupBy(c => (Month: c.Tx.Date.ToString("yyyy-MM"), Flow: c.Flow ?? (c.Tx.Amount < 0 ? "refund" : "spend"))).OrderBy(g => g.Key.Month).ThenBy(g => g.Key.Flow))
                Console.WriteLine($"    {g.Key.Month} {g.Key.Flow,-9} {g.Count(),3} rows  total {g.Sum(c => c.Tx.Amount),12:0.00}");
            if (!apply || toImport.Count == 0) { if (!apply) Console.WriteLine("  (dry run: nothing written)"); continue; }

            var (countBefore, sumBefore) = (existing.Count, existing.Sum(t => t.Amount));
            await using var dbTx = UnitOfWork.Begin();
            foreach (var (tx, flow, method, period, itemId) in toImport)
            {
                var (categoryKey, categoryId) = WellSpent.Application.Plaid.PlaidSyncCategoryResolution.ResolveId(tx.Name, tx.PfcPrimary, tx.PfcDetailed, categoryIds);
                await transactions.CreateTransactionAsync(new Transaction
                {
                    Name = tx.Name, Amount = tx.Amount, PlannedAmount = tx.Amount, Date = tx.Date, BudgetPeriodId = period.Id,
                    CategoryId = categoryId, PaymentMethodId = method.Id, TransactionFrequencyId = 1, TransactionTypeId = 2,
                    PlaidTransactionId = tx.PlaidId, PlaidItemId = itemId, Flow = flow,
                    PlaidPfcPrimary = string.IsNullOrEmpty(tx.PfcPrimary) ? null : tx.PfcPrimary, PlaidPfcDetailed = string.IsNullOrEmpty(tx.PfcDetailed) ? null : tx.PfcDetailed,
                    PlaidReferenceNumber = string.IsNullOrEmpty(tx.ReferenceNumber) ? null : tx.ReferenceNumber, PlaidPpdId = string.IsNullOrEmpty(tx.PpdId) ? null : tx.PpdId,
                }, CancellationToken.None);
                logger.LogInformation("missing_import.created profile_id={ProfileId} plaid_item_id={PlaidItemId} plaid_id={PlaidId} date={Date} amount={Amount} flow={Flow} category={Category}", profileId, itemId, tx.PlaidId, tx.Date, tx.Amount, flow, categoryKey);
            }

            var after = new List<Transaction>();
            foreach (var pr in periods) after.AddRange(await transactions.ListTransactionsAsync(pr.Id, null, null, null, CancellationToken.None) ?? []);
            var untouched = existing.All(e => after.Any(a => a.Id == e.Id && a.Amount == e.Amount && a.BudgetPeriodId == e.BudgetPeriodId));
            if (after.Count != countBefore + toImport.Count || !untouched)
            {
                await dbTx.RollbackAsync();
                failed++;
                Console.Error.WriteLine($"{profileId}: ROLLED BACK - expected {countBefore + toImport.Count} rows, found {after.Count}; every existing row unchanged: {untouched}");
                continue;
            }
            await dbTx.CommitAsync();
            Console.WriteLine($"{profileId}: committed - {toImport.Count} rows added, {countBefore} existing rows untouched ({countBefore} -> {after.Count})");
        }
        catch (Exception ex)
        {
            failed++;
            logger.LogError(ex, "realign.missing_imports_profile_failed profile_id={ProfileId}", profileId);
            Console.Error.WriteLine($"{profileId}: failed - nothing written");
        }
    }
    return failed == 0 ? 0 : 1;
}

if (args.Contains("--audit-posted-dates"))
{
    foreach (var profileId in profileIds)
    {
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var profiles = sp.GetRequiredService<IBudgetProfileRepository>();
        var transactions = sp.GetRequiredService<ITransactionRepository>();
        var plaidItems = sp.GetRequiredService<IPlaidItemRepository>();
        var plaid = sp.GetRequiredService<WellSpent.Application.Abstractions.IPlaidClient>();
        var crypto = sp.GetRequiredService<WellSpent.Application.Abstractions.ICryptoService>();
        try
        {
            var periods = (await profiles.ListPeriodsAsync(profileId, CancellationToken.None)).ToDictionary(p => p.Id);
            var candidates = new List<(Transaction Local, string PlaidId, DateOnly NewDate, BudgetPeriod? Target, bool Settles)>();
            var items = (await plaidItems.ListNonDisconnectedAsync(CancellationToken.None)).Where(i => i.BudgetProfileId == profileId).ToList();
            Console.WriteLine($"{profileId}: {items.Count} bank connection(s)");
            foreach (var item in items)
            {
                // Full history from an empty cursor; nothing is stored, so the connection's real cursor is untouched.
                var sync = await plaid.SyncTransactionsAsync(crypto.Decrypt(item.AccessToken, config.EncryptionKey), "", CancellationToken.None);
                foreach (var tx in sync.Added)
                {
                    var flow = WellSpent.Application.Plaid.PlaidFlowMapping.Resolve(tx.Name, tx.PfcPrimary, tx.PfcDetailed);
                    if (!WellSpent.Application.Plaid.PlaidFlowMapping.IsBankMovement(flow) || tx.Pending || tx.PostedDate == default) continue;
                    // A row still stored under its pending id has not been settled by a regular sync yet.
                    var local = await transactions.GetTransactionByPlaidIdAsync(tx.PlaidId, CancellationToken.None);
                    var settles = false;
                    if (local is null && !string.IsNullOrEmpty(tx.PendingTransactionId))
                    {
                        local = await transactions.GetTransactionByPlaidIdAsync(tx.PendingTransactionId, CancellationToken.None);
                        settles = local is not null;
                    }
                    if (local?.Date is not { } stored || (stored == tx.PostedDate && !settles)) continue;
                    var target = await profiles.GetPeriodByDateAsync(profileId, tx.PostedDate, CancellationToken.None);
                    candidates.Add((local, tx.PlaidId, tx.PostedDate, target, settles));
                }
            }

            foreach (var c in candidates.OrderBy(c => c.NewDate))
            {
                var from = periods.TryGetValue(c.Local.BudgetPeriodId ?? Guid.Empty, out var fromPeriod) ? fromPeriod : null;
                var moves = c.Target is not null && c.Target.Id != c.Local.BudgetPeriodId && !c.Local.PeriodOverridden;
                Console.WriteLine($"    {c.Local.Date:yyyy-MM-dd} -> {c.NewDate:yyyy-MM-dd} {c.Local.Flow,-9} {c.Local.Amount,10} {c.Local.Name?[..Math.Min(c.Local.Name.Length, 30)]}"
                    + (c.Settles ? "   [still stored under its pending id, will settle]" : "") + (moves ? $"   MOVES period {from?.StartDate:yyyy-MM-dd} -> {c.Target!.StartDate:yyyy-MM-dd}" : c.Target is null ? "   (no period holds the new date, left in place)" : ""));
            }
            Console.WriteLine($"{profileId}: {candidates.Count} row(s) differ from their posted date");
            if (!apply || candidates.Count == 0) continue;

            var before = new List<Transaction>();
            foreach (var p in periods.Values) before.AddRange(await transactions.ListTransactionsAsync(p.Id, null, null, null, CancellationToken.None) ?? []);
            var (countBefore, sumBefore) = (before.Count, before.Sum(t => t.Amount));
            await using var dbTx = UnitOfWork.Begin();
            foreach (var c in candidates)
            {
                await transactions.RepointTransactionPlaidIdAsync(c.Local.PlaidTransactionId ?? c.PlaidId, c.PlaidId, c.Local.Name ?? "", c.Local.Amount, c.NewDate, null, CancellationToken.None);
                if (c.Target is not null && c.Target.Id != c.Local.BudgetPeriodId && !c.Local.PeriodOverridden)
                    await transactions.ReassignPeriodAsync(c.Local.Id, c.Target.Id, CancellationToken.None);
            }
            var after = new List<Transaction>();
            foreach (var p in periods.Values) after.AddRange(await transactions.ListTransactionsAsync(p.Id, null, null, null, CancellationToken.None) ?? []);
            if (after.Count != countBefore || after.Sum(t => t.Amount) != sumBefore)
            {
                await dbTx.RollbackAsync();
                failed++;
                Console.Error.WriteLine($"{profileId}: ROLLED BACK — count {countBefore}->{after.Count}, sum {sumBefore}->{after.Sum(t => t.Amount)}");
                continue;
            }
            await dbTx.CommitAsync();
            Console.WriteLine($"{profileId}: committed — {candidates.Count} dates corrected, {countBefore} transactions and the same total before and after");
        }
        catch (Exception ex)
        {
            failed++;
            logger.LogError(ex, "realign.posted_dates_profile_failed profile_id={ProfileId}", profileId);
            Console.Error.WriteLine($"{profileId}: failed — nothing written");
        }
    }
    return failed == 0 ? 0 : 1;
}

if (args.Contains("--audit-boundaries"))
{
    foreach (var profileId in profileIds)
    {
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var profiles = sp.GetRequiredService<IBudgetProfileRepository>();
        var transactions = sp.GetRequiredService<ITransactionRepository>();
        var trigger = sp.GetRequiredService<PaycheckPeriodTrigger>();
        try
        {
            var profile = await profiles.GetByIdAsync(profileId, CancellationToken.None);
            var sources = await profiles.ListIncomeSourcesAsync(profileId, CancellationToken.None) ?? [];
            var periods = (await profiles.ListPeriodsAsync(profileId, CancellationToken.None)).OrderBy(p => p.StartDate).ToList();
            var personByMethod = new Dictionary<Guid, int?>();
            Task<List<Transaction>> Load(BudgetPeriod p) => transactions.ListTransactionsAsync(p.Id, null, null, null, CancellationToken.None).ContinueWith(t => (t.Result ?? []).ToList());

            async Task<Dictionary<Guid, decimal>> Snapshot()
            {
                var all = new Dictionary<Guid, decimal>();
                foreach (var p in await profiles.ListPeriodsAsync(profileId, CancellationToken.None))
                    foreach (var t in await Load(p)) all[t.Id] = t.Amount;
                return all;
            }

            var before = await Snapshot();
            await using var dbTx = apply ? UnitOfWork.Begin() : null;
            Console.WriteLine($"{profileId}: {periods.Count} periods");
            var effectiveStart = periods.Count > 0 ? periods[0].StartDate : default;
            var deletedIds = new HashSet<Guid>();
            var changes = 0;
            for (var i = 0; i + 1 < periods.Count; i++)
            {
                var (prev, next) = (periods[i], periods[i + 1]);
                var inWindow = (await Load(prev)).Concat(await Load(next));
                DateOnly? best = null; string bestName = ""; decimal bestAmount = 0;
                foreach (var d in inWindow.Where(t => t.Flow == TransactionFlow.Income && !t.IsExcluded && t.Date is not null && t.PaymentMethodId is not null).OrderBy(t => t.Date))
                {
                    var date = d.Date!.Value;
                    if (Math.Abs(date.DayNumber - next.StartDate.DayNumber) > 10) continue;
                    if (!personByMethod.TryGetValue(d.PaymentMethodId!.Value, out var person))
                    {
                        try { person = await profiles.GetPaymentMethodBudgetPersonIdAsync(d.PaymentMethodId!.Value, CancellationToken.None); } catch (NotFoundException) { person = null; }
                        personByMethod[d.PaymentMethodId!.Value] = person;
                    }
                    if (person is null) continue;
                    var mine = sources.Where(x => x.BudgetPersonId == person).ToList();
                    if (!IncomePeriodDates.QualifiesAsStartingPaycheck(mine, date, Math.Abs(d.Amount), effectiveStart, profile.Cycle)) continue;
                    best = date; bestName = d.Name ?? ""; bestAmount = d.Amount; break;
                }

                var label = $"  {prev.StartDate:yyyy-MM-dd}..{prev.EndDate:yyyy-MM-dd} | {next.StartDate:yyyy-MM-dd}..{next.EndDate:yyyy-MM-dd}";
                if (best is null) { Console.WriteLine($"{label}  no qualifying paycheck near the boundary (left as is)"); effectiveStart = next.StartDate; continue; }
                if (best == next.StartDate) { Console.WriteLine($"{label}  boundary {next.StartDate:yyyy-MM-dd} ok"); effectiveStart = next.StartDate; continue; }

                var outcome = await trigger.RealignBoundaryAsync(prev, next, best.Value, dryRun: !apply, CancellationToken.None);
                Console.WriteLine($"{label}  boundary {next.StartDate:yyyy-MM-dd} -> {best:yyyy-MM-dd} via {bestName[..Math.Min(bestName.Length, 18)]} {bestAmount}: {outcome.Result} moved={outcome.Moved} deleted_duplicates={outcome.DeletedDuplicates} kept={outcome.KeptOverridden}");
                foreach (var id in outcome.Deleted) { deletedIds.Add(id); Console.WriteLine($"      duplicate unpaid bill removed: {id}"); }
                changes++;
                if (apply)
                {
                    prev.EndDate = best.Value.AddDays(-1);
                    next.StartDate = best.Value;
                }
                effectiveStart = best.Value;
            }

            if (!apply || changes == 0) continue;
            var after = await Snapshot();
            var lost = before.Keys.Where(id => !after.ContainsKey(id) && !deletedIds.Contains(id)).ToList();
            var changed = before.Where(kv => after.TryGetValue(kv.Key, out var amount) && amount != kv.Value).Select(kv => kv.Key).ToList();
            var added = after.Keys.Where(id => !before.ContainsKey(id)).ToList();
            var keptSumOk = before.Where(kv => !deletedIds.Contains(kv.Key)).Sum(kv => kv.Value) == after.Where(kv => before.ContainsKey(kv.Key)).Sum(kv => kv.Value);
            if (lost.Count > 0 || changed.Count > 0 || added.Count > 0 || !keptSumOk)
            {
                await dbTx!.RollbackAsync();
                failed++;
                Console.Error.WriteLine($"{profileId}: ROLLED BACK — lost={lost.Count} changed={changed.Count} added={added.Count} kept_sum_ok={keptSumOk}");
                continue;
            }
            await dbTx!.CommitAsync();
            Console.WriteLine($"{profileId}: committed — {before.Count} transactions before, {after.Count} after, {deletedIds.Count} duplicates removed as logged, same total on every kept transaction");
        }
        catch (Exception ex)
        {
            failed++;
            logger.LogError(ex, "realign.audit_profile_failed profile_id={ProfileId}", profileId);
            Console.Error.WriteLine($"{profileId}: failed — nothing written");
        }
    }
    return failed == 0 ? 0 : 1;
}

if (pairTransfers)
{
    if (only is null) { Console.Error.WriteLine("--pair-transfers needs --profile=<guid>"); return 2; }
    var profileId = Guid.Parse(only);
    await using var scope = provider.CreateAsyncScope();
    var sp = scope.ServiceProvider;
    var profiles = sp.GetRequiredService<IBudgetProfileRepository>();
    var transactions = sp.GetRequiredService<ITransactionRepository>();

    var all = new List<Transaction>();
    foreach (var period in await profiles.ListPeriodsAsync(profileId, CancellationToken.None))
        all.AddRange(await transactions.ListTransactionsAsync(period.Id, null, null, null, CancellationToken.None) ?? []);
    var open = all.Where(t => t.Flow == TransactionFlow.Transfer && !t.IsExcluded).OrderBy(t => t.Date).ThenBy(t => t.Id).ToList();
    var pairs = new List<(Transaction Out, Transaction In)>();
    foreach (var tx in open.Where(t => t.Amount > 0).ToList())
    {
        if (!open.Contains(tx)) continue;
        var mirror = WellSpent.Application.Transactions.OwnTransferPairer.FindCounterpart(tx, open);
        if (mirror is null) continue;
        pairs.Add((tx, mirror));
        open.Remove(tx);
        open.Remove(mirror);
    }
    Console.WriteLine($"{profileId}: {pairs.Count} pair(s) of {all.Count(t => t.Flow == TransactionFlow.Transfer && !t.IsExcluded)} open transfers");
    foreach (var (o, i) in pairs) Console.WriteLine($"    {o.Date:yyyy-MM-dd} {o.Amount,10} {o.Name?[..Math.Min(o.Name.Length, 34)]}   <->   {i.Date:yyyy-MM-dd} {i.Amount,10} {i.Name?[..Math.Min(i.Name.Length, 34)]}");
    if (!apply || pairs.Count == 0) return 0;

    var sumBefore = all.Sum(t => t.Amount);
    await using var dbTx = UnitOfWork.Begin();
    foreach (var (o, i) in pairs)
    {
        await transactions.SetFlowAsync(o.Id, TransactionFlow.OwnTransfer, CancellationToken.None);
        await transactions.SetFlowAsync(i.Id, TransactionFlow.OwnTransfer, CancellationToken.None);
    }
    var countAfter = 0; decimal sumAfter = 0; var moved = 0;
    foreach (var period in await profiles.ListPeriodsAsync(profileId, CancellationToken.None))
        foreach (var t in await transactions.ListTransactionsAsync(period.Id, null, null, null, CancellationToken.None) ?? [])
        { countAfter++; sumAfter += t.Amount; if (t.Flow == TransactionFlow.OwnTransfer) moved++; }
    if (countAfter != all.Count || sumAfter != sumBefore)
    {
        await dbTx.RollbackAsync();
        Console.Error.WriteLine($"ROLLED BACK — count {all.Count}->{countAfter}, sum {sumBefore}->{sumAfter}");
        return 1;
    }
    await dbTx.CommitAsync();
    Console.WriteLine($"committed — {pairs.Count * 2} legs marked own_transfer; {countAfter} transactions and the same total before and after");
    return 0;
}

if (fillMissing)
{
    foreach (var profileId in profileIds)
    {
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var profiles = sp.GetRequiredService<IBudgetProfileRepository>();
        var transactions = sp.GetRequiredService<ITransactionRepository>();
        var fixedExpenses = sp.GetRequiredService<IFixedExpenseRepository>();
        try
        {
            var profile = await profiles.GetByIdAsync(profileId, CancellationToken.None);
            var latest = (await profiles.ListPeriodsAsync(profileId, CancellationToken.None)).OrderByDescending(p => p.StartDate).First();
            var missing = new List<string>();
            var toCreate = new List<(WellSpent.Domain.Entities.FixedExpense Fe, DateOnly Date)>();
            foreach (var fe in await fixedExpenses.ListAsync(profileId, CancellationToken.None) ?? [])
            {
                if (WellSpent.Application.FixedExpenses.FixedExpenseScheduling.IsWeekUnit(fe)) continue;
                foreach (var date in WellSpent.Application.FixedExpenses.FixedExpenseScheduling.DueDatesInPeriod(fe, latest.StartDate, latest.EndDate))
                {
                    if (fe.EndDate is { } last && date > last) continue;
                    if (onlyBill is not null && !string.Equals(fe.Name, onlyBill, StringComparison.OrdinalIgnoreCase)) continue;
                    if (await fixedExpenses.HasTransactionOnDateAsync(fe.Id, date, CancellationToken.None)) continue;
                    missing.Add($"{date:yyyy-MM-dd} {fe.Name} {fe.PlannedAmount}");
                    toCreate.Add((fe, date));
                }
            }
            Console.WriteLine($"{profileId}: period {latest.StartDate:yyyy-MM-dd}..{latest.EndDate:yyyy-MM-dd} is missing {missing.Count} bill(s)");
            foreach (var m in missing.Order()) Console.WriteLine($"    {m}");
            if (!apply || missing.Count == 0) continue;

            await using var dbTx = UnitOfWork.Begin();
            if (onlyBill is null)
            {
                await BudgetPeriodRollover.SpawnFixedExpensesAsync(profiles, transactions, fixedExpenses, logger, profile, latest.Id, latest.StartDate, latest.EndDate, CancellationToken.None);
            }
            else
            {
                // Just the named bill, exactly as rollover would have created it.
                foreach (var (fe, date) in toCreate)
                {
                    await transactions.CreateTransactionAsync(new Transaction
                    {
                        Name = fe.Name, Amount = fe.PlannedAmount, PlannedAmount = fe.PlannedAmount, Date = date, BudgetPeriodId = latest.Id,
                        CategoryId = fe.CategoryId, PaymentMethodId = fe.PaymentMethodId, TransactionTypeId = 1, FixedExpenseId = fe.Id,
                        Flow = fe.Flow ?? TransactionFlow.Spend,
                    }, CancellationToken.None);
                    logger.LogInformation("fill_missing_bills.created profile_id={ProfileId} fixed_expense_id={FixedExpenseId} date={Date}", profileId, fe.Id, date);
                }
            }
            await dbTx.CommitAsync();
            Console.WriteLine($"{profileId}: created the missing bills");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "fill_missing_bills.profile_failed profile_id={ProfileId}", profileId);
            Console.Error.WriteLine($"{profileId}: failed — nothing written");
            return 1;
        }
    }
    return 0;
}

foreach (var profileId in profileIds)
{
    await using var scope = provider.CreateAsyncScope();
    var sp = scope.ServiceProvider;
    var profiles = sp.GetRequiredService<IBudgetProfileRepository>();
    var transactions = sp.GetRequiredService<ITransactionRepository>();
    var trigger = sp.GetRequiredService<PaycheckPeriodTrigger>();

    try
    {
        var periods = (await profiles.ListPeriodsAsync(profileId, CancellationToken.None)).OrderByDescending(p => p.StartDate).ToList();
        if (periods.Count < 2) { Console.WriteLine($"{profileId}: skipped (fewer than two periods)"); continue; }
        var (latest, previous) = (periods[0], periods[1]);

        async Task<Dictionary<Guid, decimal>> Snapshot()
        {
            var all = new Dictionary<Guid, decimal>();
            foreach (var p in await profiles.ListPeriodsAsync(profileId, CancellationToken.None))
                foreach (var t in await transactions.ListTransactionsAsync(p.Id, null, null, null, CancellationToken.None) ?? [])
                    all[t.Id] = t.Amount;
            return all;
        }

        var candidates = new List<Transaction>();
        foreach (var p in new[] { previous, latest })
            candidates.AddRange((await transactions.ListTransactionsAsync(p.Id, null, null, null, CancellationToken.None) ?? [])
                .Where(t => t.Flow == TransactionFlow.Income && !t.IsExcluded && t.Date is not null));

        var before = await Snapshot();
        await using var dbTx = apply ? UnitOfWork.Begin() : null;

        PaycheckPeriodTrigger.Outcome? applied = null;
        foreach (var deposit in candidates.OrderBy(t => t.Date))
        {
            var outcome = await trigger.TryApplyAsync(profileId, deposit, CancellationToken.None, dryRun: !apply);
            if (outcome.Result.StartsWith("skipped", StringComparison.Ordinal)) continue;
            applied = outcome;
            Console.WriteLine($"{profileId}: {outcome.Result} on deposit {deposit.Date:yyyy-MM-dd} ({deposit.Amount}) — moved={outcome.Moved} deleted_duplicates={outcome.DeletedDuplicates} kept_overridden={outcome.KeptOverridden}");
            foreach (var id in outcome.Deleted) Console.WriteLine($"    would delete duplicate/respawnable unpaid bill {id}");
            break;
        }
        if (applied is null) { Console.WriteLine($"{profileId}: boundary already right"); continue; }
        if (!apply) continue;

        var after = await Snapshot();
        var deleted = applied.Deleted.ToHashSet();
        var lost = before.Keys.Where(id => !after.ContainsKey(id) && !deleted.Contains(id)).ToList();
        var changed = before.Where(kv => after.TryGetValue(kv.Key, out var amount) && amount != kv.Value).Select(kv => kv.Key).ToList();
        // Bills for days a period gained when its end moved out are new rows, never replacements: every pre-existing
        // transaction must survive unchanged, and only the logged deletes may disappear.
        var added = after.Keys.Where(id => !before.ContainsKey(id)).ToList();
        var keptSumOk = before.Where(kv => !deleted.Contains(kv.Key)).Sum(kv => kv.Value) == after.Where(kv => before.ContainsKey(kv.Key)).Sum(kv => kv.Value);
        if (lost.Count > 0 || changed.Count > 0 || !keptSumOk)
        {
            await dbTx!.RollbackAsync();
            failed++;
            Console.Error.WriteLine($"{profileId}: ROLLED BACK — lost={lost.Count} changed={changed.Count} kept_sum_ok={keptSumOk}");
            continue;
        }
        await dbTx!.CommitAsync();
        Console.WriteLine($"{profileId}: committed — {before.Count} transactions before, {after.Count - added.Count} of them kept, {deleted.Count} removed as logged, {added.Count} new bills for days the period gained (sum {added.Sum(id => after[id])})");
    }
    catch (Exception ex)
    {
        failed++;
        logger.LogError(ex, "realign.profile_failed profile_id={ProfileId}", profileId);
    }
}

Console.WriteLine(failed == 0 ? "done" : $"done with {failed} failed budget(s)");
return failed == 0 ? 0 : 1;

internal sealed record ReimportedCopy(Guid Id, DateTime Date, decimal Amount, string Name, string Account);

internal sealed record ReviewRef(Guid Id, Guid TransactionId, Guid MatchedTransactionId);

internal static class TransactionCount
{
    public static async Task<long> OfAsync(NpgsqlDataSource dataSource, Guid profileId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<long>(
            "select count(*) from transaction t join budget_period p on p.id = t.budget_period_id where p.budget_profile_id = @profileId", new { profileId });
    }
}

// One ambient transaction: Npgsql reuses a single physical connection for every sequential repository call inside it,
// so leaving without CommitAsync (rollback, or an exception) undoes all of them. Repositories must not open two connections at once.
internal sealed class UnitOfWork : IAsyncDisposable
{
    private readonly System.Transactions.TransactionScope _scope = new(
        System.Transactions.TransactionScopeOption.Required,
        new System.Transactions.TransactionOptions { Timeout = TimeSpan.FromMinutes(10) },
        System.Transactions.TransactionScopeAsyncFlowOption.Enabled);

    public static UnitOfWork Begin() => new();

    public Task CommitAsync() { _scope.Complete(); return Task.CompletedTask; }

    public Task RollbackAsync() => Task.CompletedTask;

    public ValueTask DisposeAsync() { _scope.Dispose(); return ValueTask.CompletedTask; }
}
