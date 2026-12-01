using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WellSpent.Application;
using WellSpent.Application.Budgets;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Infrastructure;
using WellSpent.Infrastructure.Configuration;

// Manual ops tool — not deployed. Re-checks every paydays budget's latest period boundary against
// its real paychecks and pulls a late-found earlier one back, through the same code path the live
// trigger uses. Prints the plan by default; --apply performs it, one database transaction per
// budget that is rolled back if any transaction would be lost or changed.
//
//   dotnet run --project src/WellSpent.Jobs.RealignPaydayPeriods -- [--profile=<guid>] [--apply]
var apply = args.Contains("--apply");
var only = args.FirstOrDefault(a => a.StartsWith("--profile=", StringComparison.Ordinal))?["--profile=".Length..];

var config = AppConfig.Load();
var services = new ServiceCollection();
services.AddLogging(b => b.AddConsole().AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning));
services.AddInfrastructure(config, applicationName: $"wellspent-realign-periods-{config.Env}");
services.AddApplication();
services.Configure<AuthOptions>(o =>
{
    o.FrontendUrl = config.FrontendUrl;
    o.ResendFromEmail = config.ResendFromEmail;
    o.EncryptionKey = config.EncryptionKey;
});
await using var provider = services.BuildServiceProvider();
var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("RealignPaydayPeriods");

List<Guid> profileIds;
await using (var listScope = provider.CreateAsyncScope())
    profileIds = await listScope.ServiceProvider.GetRequiredService<IBudgetProfileRepository>().ListPaydaysProfileIdsAsync(CancellationToken.None);
if (only is not null) profileIds = profileIds.Where(id => id.ToString() == only).ToList();

Console.WriteLine($"mode={(apply ? "APPLY" : "DRY RUN")} paydays_profiles={profileIds.Count}");
var failed = 0;

foreach (var profileId in profileIds)
{
    await using var scope = provider.CreateAsyncScope();
    var sp = scope.ServiceProvider;
    var profiles = sp.GetRequiredService<IBudgetProfileRepository>();
    var transactions = sp.GetRequiredService<ITransactionRepository>();
    var trigger = sp.GetRequiredService<PaycheckPeriodTrigger>();
    var db = sp.GetRequiredService<WellSpentDbContext>();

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
        await using var dbTx = apply ? await db.Database.BeginTransactionAsync() : null;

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
