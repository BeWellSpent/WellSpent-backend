using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Budgets;
using WellSpent.Application.Configuration;
using WellSpent.Application.FixedExpenses;
using WellSpent.Application.Notifications;
using WellSpent.Application.TransactionReviews;
using WellSpent.Application.Transactions;
using WellSpent.Domain.Abstractions;
using WellSpent.Application.TransferSuggestions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Plaid;

/// <summary>Mirrors plaid_sync.go: three entry points funnel into one per-item core. Safe to call from a background task.</summary>
public sealed class PlaidSyncEngine(
    IPlaidItemRepository items,
    IUserRepository users,
    IBudgetProfileRepository budgets,
    ITransactionRepository transactions,
    IFixedExpenseRepository fixedExpenses,
    ITransactionReviewRepository reviews,
    IPlaidClient plaid,
    ICryptoService crypto,
    NotificationDispatcher notifications,
    PaycheckPeriodTrigger paycheckTrigger,
    OwnTransferPairer transferPairer,
    PlaidPaymentMethodSync paymentMethodSync,
    TransferSuggestionService transferSuggestions,
    IOptions<AuthOptions> options,
    ILogger<PlaidSyncEngine> logger)
{
    private const int VariableTypeId = 2;
    private const int OneOffFrequencyId = 1;
    private const int BackfillRows = 25;

    /// <summary>Syncs every connection currently due, grouped by budget profile — entitlement, periods, and notifications are all per-profile.</summary>
    public async Task<List<ProfileSyncResult>> SyncAllAsync(CancellationToken ct)
    {
        var dueItems = await items.ListActiveForSyncAsync(ct);
        var profiles = new List<ProfileSyncResult>();
        var indexByProfile = new Dictionary<Guid, int>();

        foreach (var item in dueItems)
        {
            var result = await SyncItemCoreAsync(item, ct);
            if (!indexByProfile.TryGetValue(item.BudgetProfileId, out var idx))
            {
                profiles.Add(new ProfileSyncResult { ProfileId = item.BudgetProfileId });
                idx = profiles.Count - 1;
                indexByProfile[item.BudgetProfileId] = idx;
            }

            profiles[idx].Items.Add(result);
        }

        foreach (var profile in profiles)
        {
            await NotifyProfileAsync(profile, ct);
        }

        return profiles;
    }

    /// <summary>Forces an immediate sync of one budget profile's connections, bypassing SyncAllAsync's daily cooldown — used by cycle-budgets right before a profile's period closes (B7, issue #68).</summary>
    public async Task<ProfileSyncResult> SyncProfileAsync(Guid profileId, CancellationToken ct)
    {
        var dueItems = await items.ListActiveForProfileSyncAsync(profileId, ct);
        var result = new ProfileSyncResult { ProfileId = profileId };
        foreach (var item in dueItems)
        {
            result.Items.Add(await SyncItemCoreAsync(item, ct));
        }

        await NotifyProfileAsync(result, ct);
        return result;
    }

    /// <summary>Syncs a single connection and notifies for it directly — used for the immediate sync fired after a connection is created or resynced, where there's no run to aggregate into.</summary>
    public async Task<ItemSyncResult> SyncItemAsync(PlaidItem item, CancellationToken ct)
    {
        var result = await SyncItemCoreAsync(item, ct);
        await NotifyProfileAsync(new ProfileSyncResult { ProfileId = item.BudgetProfileId, Items = [result] }, ct);
        return result;
    }

    /// <summary>Sends the per-budget summaries for one profile's run. Mirrors Go's notifyProfile: flattens every item's per-account counts into one aggregate, plus the total queued-for-review count.</summary>
    private async Task NotifyProfileAsync(ProfileSyncResult profile, CancellationToken ct)
    {
        var totals = new Dictionary<string, int>();
        var queued = 0;
        foreach (var item in profile.Items)
        {
            foreach (var acct in item.ByAccount)
            {
                totals[acct.Account] = totals.GetValueOrDefault(acct.Account) + acct.Count;
            }
            queued += item.Queued;
        }

        var imports = SortedAccountImports(totals);
        if (imports.Count > 0)
        {
            await notifications.HandlePlaidTransactionsImportedAsync(profile.ProfileId, imports, ct);
        }
        if (queued > 0)
        {
            await notifications.HandleReviewPendingBatchAsync(profile.ProfileId, queued, ct);
        }
        if (imports.Count > 0)
        {
            try
            {
                var cards = await transferSuggestions.DetectAsync(profile.ProfileId, ct);
                await notifications.HandleTransferSuggestionsAsync(profile.ProfileId, cards, ct);
            }
            catch (Exception ex)
            {
                // A failed detection must not fail the sync; the next run looks again.
                logger.LogError(ex, "transfer_suggestions.detect_failed profile_id={ProfileId}", profile.ProfileId);
            }
        }
    }

    /// <summary>A connection pauses after this long with no activity by its owner.</summary>
    public static readonly TimeSpan InactivityPause = TimeSpan.FromDays(30);

    /// <summary>Unknown activity never pauses: only a known, old last_active_at does.</summary>
    public static bool IsInactive(DateTimeOffset? lastActiveAt, DateTimeOffset now) => lastActiveAt is { } at && now - at > InactivityPause;

    private async Task<ItemSyncResult> SyncItemCoreAsync(PlaidItem item, CancellationToken ct)
    {
        var result = new ItemSyncResult { ItemId = item.Id, InstitutionName = item.InstitutionName ?? "" };

        // Entitled per connection owner, not per budget. A failed owner lookup does not skip the sync.
        try
        {
            var owner = await users.GetByIdAsync(item.UserId, ct);
            if (owner.Plan == "free")
            {
                logger.LogInformation("plaid.sync_skipped_unentitled plaid_item_id={PlaidItemId} institution={InstitutionName} owner_id={OwnerId}",
                    item.Id, result.InstitutionName, item.UserId);
                result.SkippedUnentitled = true;
                return result;
            }
            // An owner away for a month pauses their own connection; the cursor catches up once they are back (#140).
            if (IsInactive(owner.LastActiveAt, DateTimeOffset.UtcNow))
            {
                logger.LogInformation(
                    "plaid.sync_paused_inactive plaid_item_id={PlaidItemId} owner_id={OwnerId} budget_id={BudgetId} last_active_at={LastActiveAt}",
                    item.Id, item.UserId, item.BudgetProfileId, owner.LastActiveAt);
                result.SkippedInactive = true;
                return result;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "plaid.sync_owner_lookup_failed plaid_item_id={PlaidItemId} owner_id={OwnerId}: syncing anyway", item.Id, item.UserId);
        }

        Dictionary<string, int> categoryIds;
        try
        {
            categoryIds = await transactions.ListSystemCategoriesAsync(ct);
        }
        catch (Exception ex)
        {
            result.Error = ex;
            return result;
        }

        string accessToken;
        try
        {
            accessToken = crypto.Decrypt(item.AccessToken, options.Value.EncryptionKey);
        }
        catch (Exception ex)
        {
            result.Error = ex;
            return result;
        }

        PlaidSyncResult sync;
        try
        {
            sync = await plaid.SyncTransactionsAsync(accessToken, item.Cursor ?? "", ct);
        }
        catch (Exception ex)
        {
            try
            {
                await items.UpdateStatusAsync(item.Id, "error", ct);
            }
            catch (Exception statusEx)
            {
                // Connection stays reading "active" while actually broken.
                logger.LogError(statusEx, "plaid.sync_mark_errored_failed plaid_item_id={PlaidItemId}", item.Id);
            }

            result.Error = ex;
            return result;
        }

        logger.LogInformation("plaid.sync_fetched plaid_item_id={PlaidItemId} added={Added} modified={Modified} removed={Removed}",
            item.Id, sync.Added.Count, sync.Modified.Count, sync.RemovedIds.Count);

        // Resolved once per Plaid account: payment method + name to report it under.
        var pmCache = new Dictionary<string, (Guid? PaymentMethodId, string Name, int? BudgetPersonId)>();
        var byAccount = new Dictionary<string, int>();

        var fixedExpenseList = await fixedExpenses.ListAsync(item.BudgetProfileId, ct);
        var aliasesByFe = new Dictionary<Guid, List<string>>();
        foreach (var fe in fixedExpenseList)
        {
            aliasesByFe[fe.Id] = await reviews.ListAliasesAsync(fe.Id, ct);
        }

        // Income deposits imported this run; each may close an open paydays period once the loop is done.
        var incomeDeposits = new List<Transaction>();

        var importedAdded = 0;
        var autoConfirmed = 0;
        var queued = 0;
        var skippedNoPeriod = 0;
        var skippedDuplicate = 0;
        var repointedCount = 0;
        // A failed write below is not retried here: the cursor is held back so Plaid redelivers the row next sync.
        var failedWrites = 0;

        // Read once per item, not per transaction: it cannot change mid-run, and a sync can import hundreds of rows.
        var autoUpdatePlanned = await FixedExpensePaymentSync.AutoUpdatePlannedAmountForAsync(budgets, item.BudgetProfileId, ct);

        // A first import (empty cursor) or any large batch (an account added through Manage accounts, a resync): history it
        // carries a second time under new ids is recognised and skipped. shortcut: a catch-up over BackfillRows is treated alike.
        var backfill = string.IsNullOrEmpty(item.Cursor) || sync.Added.Count >= BackfillRows;
        var incomingIds = backfill ? sync.Added.Select(a => a.PlaidId).ToHashSet() : [];
        var reimportPools = new Dictionary<Guid, ReimportPool>();
        var skippedReimport = 0;

        var pendingBankMovements = 0;
        foreach (var added in sync.Added)
        {
            var flow = PlaidFlowMapping.Resolve(added.Name, added.PfcPrimary, added.PfcDetailed);
            // A bank movement is imported once it posts, under its posted date; its pending version is not imported.
            if (PlaidFlowMapping.ForImport(added, flow) is not { } tx)
            {
                pendingBankMovements++;
                logger.LogInformation("plaid.sync_skipped_pending plaid_item_id={PlaidItemId} name={Name} flow={Flow} plaid_id={PlaidId}", item.Id, added.Name, flow, added.PlaidId);
                continue;
            }

            // A settled pending transaction arrives under a new PlaidId — repoint in place (issue #67).
            if (!string.IsNullOrEmpty(tx.PendingTransactionId))
            {
                var existing = await transactions.GetTransactionByPlaidIdAsync(tx.PendingTransactionId, ct);
                if (existing is not null)
                {
                    if (await SettlePendingTransactionAsync(item.Id, tx, existing, autoUpdatePlanned, ct))
                    {
                        repointedCount++;
                    }
                    else
                    {
                        failedWrites++;
                    }

                    continue;
                }
            }

            if (await transactions.ExistsTransactionByPlaidIdAsync(tx.PlaidId, ct))
            {
                skippedDuplicate++;
                logger.LogInformation("plaid.sync_skipped_duplicate plaid_item_id={PlaidItemId} name={Name} plaid_id={PlaidId}", item.Id, tx.Name, tx.PlaidId);
                continue;
            }

            var (categoryKey, categoryId) = PlaidSyncCategoryResolution.ResolveId(tx.Name, tx.PfcPrimary, tx.PfcDetailed, categoryIds);

            // Resolved before period assignment: an Income deposit's funded-date resolution
            // prefers an income source attributed to the same person as this payment method.
            Guid? paymentMethodId = null;
            int? paymentMethodPersonId = null;
            var accountName = result.InstitutionName;
            if (!string.IsNullOrEmpty(tx.AccountId))
            {
                if (!pmCache.TryGetValue(tx.AccountId, out var cached))
                {
                    cached = (null, result.InstitutionName, null);
                    var pm = await transactions.GetPaymentMethodByPlaidAccountIdAsync(tx.AccountId, ct);
                    if (pm is not null)
                    {
                        cached = (pm.Id, string.IsNullOrEmpty(pm.Alias) ? pm.Name : pm.Alias, pm.BudgetPersonId);
                    }

                    pmCache[tx.AccountId] = cached;
                }

                paymentMethodId = cached.PaymentMethodId;
                accountName = cached.Name;
                paymentMethodPersonId = cached.BudgetPersonId;
            }

            if (string.IsNullOrEmpty(accountName))
            {
                accountName = "Unknown account";
            }

            if (backfill && paymentMethodId is { } poolMethodId)
            {
                if (!reimportPools.TryGetValue(poolMethodId, out var pool))
                {
                    pool = ReimportPool.Build(await transactions.ListPlaidRowKeysAsync(poolMethodId, ct) ?? [], incomingIds);
                    reimportPools[poolMethodId] = pool;
                }
                if (pool.TryConsume(tx.Date, tx.Amount, tx.Name))
                {
                    skippedDuplicate++;
                    skippedReimport++;
                    logger.LogInformation("plaid.sync_skipped_reimport plaid_item_id={PlaidItemId} name={Name} date={Date} amount={Amount} plaid_id={PlaidId}",
                        item.Id, tx.Name, tx.Date, tx.Amount, tx.PlaidId);
                    continue;
                }
            }

            var period = await budgets.GetPeriodByDateAsync(item.BudgetProfileId, tx.Date, ct);
            // A paycheck dated after the open period's provisional end is filed in it, never skipped:
            // the paycheck trigger below then closes the period and moves it to the one it starts.
            if (period is null && flow == TransactionFlow.Income)
            {
                period = await LatestPeriodEndingBeforeAsync(item.BudgetProfileId, tx.Date, ct);
            }
            if (period is null)
            {
                skippedNoPeriod++;
                logger.LogInformation("plaid.sync_skipped_no_period plaid_item_id={PlaidItemId} name={Name} date={Date} amount={Amount} plaid_id={PlaidId}",
                    item.Id, tx.Name, tx.Date, tx.Amount, tx.PlaidId);
                continue;
            }

            Transaction inserted;
            try
            {
                inserted = await transactions.CreateTransactionAsync(new Transaction
                {
                    Name = tx.Name,
                    Amount = tx.Amount,
                    PlannedAmount = tx.Amount,
                    Date = tx.Date,
                    BudgetPeriodId = period.Id,
                    CategoryId = categoryId,
                    PaymentMethodId = paymentMethodId,
                    TransactionFrequencyId = OneOffFrequencyId,
                    TransactionTypeId = VariableTypeId,
                    PlaidTransactionId = tx.PlaidId,
                    PlaidItemId = item.Id,
                    Flow = flow, // null: spend or refund, by sign
                    // Plaid's own classification, kept so a later re-classification stays possible.
                    PlaidPfcPrimary = EmptyToNull(tx.PfcPrimary),
                    PlaidPfcDetailed = EmptyToNull(tx.PfcDetailed),
                    PlaidReferenceNumber = EmptyToNull(tx.ReferenceNumber),
                    PlaidPpdId = EmptyToNull(tx.PpdId),
                }, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "plaid.sync_insert_failed plaid_item_id={PlaidItemId} plaid_id={PlaidId}", item.Id, tx.PlaidId);
                failedWrites++;
                continue;
            }

            logger.LogInformation("plaid.sync_imported plaid_item_id={PlaidItemId} name={Name} date={Date} amount={Amount} category={Category}",
                item.Id, tx.Name, tx.Date, tx.Amount, CategoryLogValue(categoryKey, categoryId));
            importedAdded++;
            if (flow == TransactionFlow.Income) incomeDeposits.Add(inserted);
            if (flow == TransactionFlow.Transfer && options.Value.OwnTransferPairingEnabled)
            {
                try
                {
                    await transferPairer.TryPairAsync(item.BudgetProfileId, inserted, ct);
                }
                catch (Exception ex)
                {
                    // Left a plain transfer, which counts as it did before.
                    logger.LogError(ex, "plaid.sync_transfer_pairing_failed plaid_item_id={PlaidItemId} tx_id={TxId}", item.Id, inserted.Id);
                }
            }

            // Unconsumed = "newly available", counted in the per-account summary.
            var consumed = false;

            // A card payment has its own tab and never settles a bill; an amount coincidence must not pair it.
            if (flow == TransactionFlow.Payment)
            {
                logger.LogInformation("plaid.sync_skipped_bill_match plaid_item_id={PlaidItemId} name={Name} flow={Flow}", item.Id, tx.Name, flow);
                byAccount[accountName] = byAccount.GetValueOrDefault(accountName) + 1;
                continue;
            }

            // A bill whose occurrence already has a confirmed payment is out of the running: a second payment is not
            // paired to it, nor queued against it, so rescore the rest (e.g. a sibling template with the same alias).
            var candidates = fixedExpenseList;
            var (bestScore, bestFe, bestAliasHit, bestAmountOk) =
                PlaidSyncMatching.ScoreBestMatch(tx.Name, tx.Amount, categoryId, paymentMethodId, candidates, aliasesByFe);
            Transaction? unpaid = null;
            Transaction? alreadyPaid = null;
            while (bestFe is not null)
            {
                // Scoped to this transaction's own period, not every live one (issue #41).
                unpaid = await fixedExpenses.GetUnpaidTransactionInPeriodAsync(bestFe.Id, period.Id, inserted.Date, ct);
                // Falls back to an already-paid transaction (issue #90): the bill may have been marked paid by hand before this import arrived.
                alreadyPaid = unpaid is not null ? null : await fixedExpenses.GetTransactionInPeriodAsync(bestFe.Id, period.Id, inserted.Date, ct);
                var reconciled = alreadyPaid is not null &&
                    (await reviews.ListByMatchedTransactionIdAsync(alreadyPaid.Id, ct) ?? []).Any(r => r.Status == "confirmed");
                if (!reconciled) break;

                logger.LogInformation("plaid.sync_skipped_reconciled_bill plaid_item_id={PlaidItemId} name={Name} fixed_expense={FixedExpenseName} matched_transaction_id={MatchedTransactionId}",
                    item.Id, tx.Name, bestFe.Name, alreadyPaid!.Id);
                var skippedId = bestFe.Id;
                candidates = candidates.Where(f => f.Id != skippedId).ToList();
                (bestScore, bestFe, bestAliasHit, bestAmountOk) =
                    PlaidSyncMatching.ScoreBestMatch(tx.Name, tx.Amount, categoryId, paymentMethodId, candidates, aliasesByFe);
            }

            if (bestFe is null)
            {
                byAccount[accountName] = byAccount.GetValueOrDefault(accountName) + 1;
                continue;
            }

            var hasUnpaidTarget = unpaid is not null;
            var hasAnyTarget = hasUnpaidTarget || alreadyPaid is not null;

            if (bestAliasHit && bestAmountOk && hasUnpaidTarget)
            {
                consumed = await TryAutoConfirmAsync(item.Id, tx, period, inserted, unpaid!, bestFe, bestScore, autoUpdatePlanned, byAccount, accountName, ct);
                if (consumed) autoConfirmed++;
            }
            else if (bestAliasHit && bestAmountOk && alreadyPaid is not null)
            {
                consumed = await TryConfirmAlreadyPaidMatchAsync(item.Id, inserted, period, alreadyPaid, bestFe, bestScore, byAccount, accountName, ct);
                if (consumed) autoConfirmed++;
            }
            // A saved-alias hit that cannot auto-confirm (the amount drifted)
            // is still a likely match, so it goes in front of a person instead of being dropped.
            else if ((bestScore >= 80 || bestAliasHit) && hasAnyTarget)
            {
                var targetId = hasUnpaidTarget ? unpaid!.Id : alreadyPaid!.Id;
                try
                {
                    await reviews.UpsertAsync(period.Id, inserted.Id, targetId, (decimal)bestScore, ct);
                    queued++;
                    consumed = true;
                    if (hasUnpaidTarget)
                    {
                        logger.LogInformation("plaid.sync_queued_review plaid_item_id={PlaidItemId} name={Name} score={Score} fixed_expense={FixedExpenseName}",
                            item.Id, tx.Name, bestScore, bestFe.Name);
                    }
                    else
                    {
                        logger.LogInformation("plaid.sync_queued_review_already_paid plaid_item_id={PlaidItemId} name={Name} score={Score} fixed_expense={FixedExpenseName}",
                            item.Id, tx.Name, bestScore, bestFe.Name);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "plaid.sync_queue_review_failed plaid_item_id={PlaidItemId} name={Name}", item.Id, tx.Name);
                }
            }

            if (!consumed)
            {
                byAccount[accountName] = byAccount.GetValueOrDefault(accountName) + 1;
            }
        }

        foreach (var deposit in incomeDeposits.OrderBy(d => d.Date))
        {
            try
            {
                await paycheckTrigger.TryApplyAsync(item.BudgetProfileId, deposit, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "plaid.sync_paycheck_trigger_failed plaid_item_id={PlaidItemId} tx_id={TxId} date={Date}", item.Id, deposit.Id, deposit.Date);
            }
        }

        foreach (var tx in sync.Modified)
        {
            try
            {
                await transactions.UpdateTransactionFromPlaidAsync(tx.PlaidId, tx.Name, tx.Amount, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "plaid.sync_update_failed plaid_item_id={PlaidItemId} plaid_id={PlaidId}", item.Id, tx.PlaidId);
                failedWrites++;
                continue;
            }

            logger.LogInformation("plaid.sync_updated plaid_item_id={PlaidItemId} name={Name} amount={Amount}", item.Id, tx.Name, tx.Amount);
        }

        // A pending id already repointed above no longer matches here, so this delete no-ops for it.
        foreach (var plaidId in sync.RemovedIds)
        {
            try
            {
                await transactions.DeleteTransactionByPlaidIdAsync(plaidId, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "plaid.sync_delete_failed plaid_item_id={PlaidItemId} plaid_id={PlaidId}", item.Id, plaidId);
                failedWrites++;
                continue;
            }

            logger.LogInformation("plaid.sync_removed plaid_item_id={PlaidItemId} plaid_id={PlaidId}", item.Id, plaidId);
        }

        // A cursor-persist failure re-fetches the same batch next run (harmless) but must still surface.
        Exception? cursorError = null;
        if (failedWrites > 0)
        {
            // Advancing past a row that failed to write would lose it for good; held back, it comes again next sync and rows already written are skipped as duplicates.
            cursorError = new InvalidOperationException($"{failedWrites} transaction write(s) failed; cursor not advanced");
            logger.LogError("plaid.sync_cursor_held plaid_item_id={PlaidItemId} failed_writes={FailedWrites}", item.Id, failedWrites);
        }
        else
        {
            try
            {
                await items.UpdateSyncAsync(item.Id, sync.NextCursor, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "plaid.sync_update_cursor_failed plaid_item_id={PlaidItemId}", item.Id);
                cursorError = ex;
            }
        }

        // Cards' owed balance, so Reports can show what is still owed. A failure leaves the last figure in place.
        try
        {
            var accounts = await plaid.GetAccountsAsync(accessToken, ct);
            await paymentMethodSync.ApplyBalancesAsync(item, accounts.Accounts, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.sync_balances_failed plaid_item_id={PlaidItemId}", item.Id);
        }

        result.Imported = importedAdded;
        result.AutoConfirmed = autoConfirmed;
        result.Queued = queued;
        result.SkippedNoPeriod = skippedNoPeriod;
        result.SkippedDuplicate = skippedDuplicate;
        if (skippedReimport > 0)
            logger.LogWarning("plaid.sync_reimport_detected plaid_item_id={PlaidItemId} rows={Rows}: this connection carries history already imported under another link", item.Id, skippedReimport);
        result.Modified = sync.Modified.Count;
        result.Removed = sync.RemovedIds.Count;
        result.Repointed = repointedCount;
        result.ByAccount = SortedAccountImports(byAccount);
        result.Error = cursorError;

        logger.LogInformation(
            "plaid.sync_done plaid_item_id={PlaidItemId} imported={Imported} auto_confirmed={AutoConfirmed} queued={Queued} modified={Modified} removed={Removed} repointed={Repointed} skipped_no_period={SkippedNoPeriod} skipped_duplicate={SkippedDuplicate} skipped_pending_bank_movements={SkippedPending}",
            item.Id, importedAdded, autoConfirmed, queued, sync.Modified.Count, sync.RemovedIds.Count, repointedCount, skippedNoPeriod, skippedDuplicate, pendingBankMovements);

        return result;
    }

    // Each of the four steps has its own try/catch — collapsing them would hide which one failed.
    private async Task<bool> TryAutoConfirmAsync(
        Guid itemId, PlaidImportedTransaction tx, BudgetPeriod period, Transaction inserted, Transaction unpaid,
        FixedExpense bestFe, double bestScore, bool autoUpdatePlanned,
        Dictionary<string, int> byAccount, string accountName, CancellationToken ct)
    {
        try
        {
            await FixedExpensePaymentSync.MarkPaidAsync(
                transactions, fixedExpenses, unpaid.Id, period.Id, tx.Amount, tx.Date,
                autoUpdatePlanned, logger, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.sync_auto_confirm_mark_paid_failed plaid_item_id={PlaidItemId} name={Name}", itemId, tx.Name);
            byAccount[accountName] = byAccount.GetValueOrDefault(accountName) + 1;
            return false;
        }

        TransactionReview review;
        try
        {
            review = await reviews.UpsertAsync(period.Id, inserted.Id, unpaid.Id, (decimal)bestScore, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.sync_auto_confirm_create_review_failed plaid_item_id={PlaidItemId} name={Name}", itemId, tx.Name);
            byAccount[accountName] = byAccount.GetValueOrDefault(accountName) + 1;
            return false;
        }

        try
        {
            await reviews.UpdateStatusAsync(review.Id, "confirmed", ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.sync_auto_confirm_update_review_failed plaid_item_id={PlaidItemId} name={Name} review_id={ReviewId}", itemId, tx.Name, review.Id);
            byAccount[accountName] = byAccount.GetValueOrDefault(accountName) + 1;
            return false;
        }

        try
        {
            await transactions.SetTransactionExcludedAsync(inserted.Id, period.Id, true, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.sync_auto_confirm_exclude_failed plaid_item_id={PlaidItemId} name={Name}", itemId, tx.Name);
            byAccount[accountName] = byAccount.GetValueOrDefault(accountName) + 1;
            return false;
        }

        logger.LogInformation("plaid.sync_auto_confirmed plaid_item_id={PlaidItemId} name={Name} fixed_expense={FixedExpenseName}", itemId, tx.Name, bestFe.Name);
        return true;
    }

    // The fixed side is already paid by hand (issue #90) — reuses ConfirmTransactionReview's own confirm path, which already skips a second mark-paid.
    private async Task<bool> TryConfirmAlreadyPaidMatchAsync(
        Guid itemId, Transaction inserted, BudgetPeriod period, Transaction alreadyPaid,
        FixedExpense bestFe, double bestScore, Dictionary<string, int> byAccount, string accountName, CancellationToken ct)
    {
        TransactionReview review;
        try
        {
            review = await reviews.UpsertAsync(period.Id, inserted.Id, alreadyPaid.Id, (decimal)bestScore, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.sync_auto_confirm_create_review_failed plaid_item_id={PlaidItemId} name={Name}", itemId, inserted.Name);
            byAccount[accountName] = byAccount.GetValueOrDefault(accountName) + 1;
            return false;
        }

        try
        {
            await TransactionReviewConfirmation.ConfirmTransactionMatchAsync(
                transactions, fixedExpenses, reviews, budgets, review, period.BudgetProfileId, logger, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.sync_auto_confirm_already_paid_failed plaid_item_id={PlaidItemId} name={Name} review_id={ReviewId}", itemId, inserted.Name, review.Id);
            byAccount[accountName] = byAccount.GetValueOrDefault(accountName) + 1;
            return false;
        }

        logger.LogInformation("plaid.sync_auto_confirm_already_paid plaid_item_id={PlaidItemId} name={Name} fixed_expense={FixedExpenseName}", itemId, inserted.Name, bestFe.Name);
        return true;
    }

    // Mirrors Go's settlePendingTransaction — UPDATE-in-place, never delete+reinsert (issue #67).
    private async Task<bool> SettlePendingTransactionAsync(Guid itemId, PlaidImportedTransaction tx, Transaction existing, bool autoUpdatePlanned, CancellationToken ct)
    {
        Transaction repointed;
        try
        {
            repointed = await transactions.RepointTransactionPlaidIdAsync(tx.PendingTransactionId, tx.PlaidId, tx.Name, tx.Amount, tx.Date, itemId, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.settle_repoint_failed plaid_item_id={PlaidItemId} old_plaid_id={OldPlaidId} new_plaid_id={NewPlaidId}",
                itemId, tx.PendingTransactionId, tx.PlaidId);
            return false;
        }

        logger.LogInformation("plaid.settle_repointed plaid_item_id={PlaidItemId} name={Name} date={Date} amount={Amount} old_plaid_id={OldPlaidId} new_plaid_id={NewPlaidId}",
            itemId, tx.Name, tx.Date, tx.Amount, tx.PendingTransactionId, tx.PlaidId);

        var review = await reviews.GetByTransactionIdAsync(existing.Id, ct);
        if (review is null || review.Status != "confirmed")
        {
            return true;
        }

        if (repointed.Amount == existing.Amount)
        {
            return true;
        }

        Transaction matchedTx;
        try
        {
            matchedTx = await transactions.GetTransactionAsync(review.MatchedTransactionId, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.settle_read_matched_failed plaid_item_id={PlaidItemId} matched_transaction_id={MatchedTransactionId}",
                itemId, review.MatchedTransactionId);
            return true;
        }

        if (matchedTx.BudgetPeriodId is not { } matchedPeriodId)
        {
            return true;
        }

        try
        {
            // Re-syncing a settled amount, not a fresh payment.
            await FixedExpensePaymentSync.MarkPaidAsync(
                transactions, fixedExpenses, matchedTx.Id, matchedPeriodId, repointed.Amount,
                matchedTx.PaidDate ?? tx.Date, autoUpdatePlanned, logger, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.settle_update_paid_amount_failed plaid_item_id={PlaidItemId} matched_transaction_id={MatchedTransactionId}",
                itemId, review.MatchedTransactionId);
            return true;
        }

        logger.LogInformation("plaid.settle_paid_amount_updated plaid_item_id={PlaidItemId} matched_transaction_id={MatchedTransactionId} amount={Amount}",
            itemId, review.MatchedTransactionId, tx.Amount);
        return true;
    }

    /// <summary>
    /// The regular income source whose own schedule's next occurrence on/after <paramref name="depositDate"/>
    /// is closest to it — preferring a source attributed to the same person as the payment method, falling
    /// back to every regular source when none match (or the payment method has no person).
    /// </summary>
    /// <summary>The profile's latest period when `date` falls after its end, else null.</summary>
    private async Task<BudgetPeriod?> LatestPeriodEndingBeforeAsync(Guid profileId, DateOnly date, CancellationToken ct)
    {
        try
        {
            var latest = await budgets.GetLatestPeriodAsync(profileId, ct);
            return date > latest.EndDate ? latest : null;
        }
        catch (NotFoundException)
        {
            return null;
        }
    }

    private static string? EmptyToNull(string v) => string.IsNullOrEmpty(v) ? null : v;

    // Distinguishes an "unmapped" import from a correctly categorized one in the logs.
    private static string CategoryLogValue(string categoryKey, int? categoryId) => categoryId is not null
        ? categoryKey
        : categoryKey.Length > 0 ? $"{categoryKey} (unmapped — no matching system category)" : "none";

    private static List<AccountImport> SortedAccountImports(Dictionary<string, int> totals) =>
        totals.Count == 0
            ? []
            : totals
                .Select(kv => new AccountImport(kv.Key, kv.Value))
                .OrderByDescending(a => a.Count)
                .ThenBy(a => a.Account, StringComparer.Ordinal)
                .ToList();
}
