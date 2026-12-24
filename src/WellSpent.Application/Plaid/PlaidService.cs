using System.Globalization;
using Going.Plaid.Webhook;
using Going.Plaid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Common;
using WellSpent.Application.Configuration;
using WellSpent.Application.Users;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Plaid;

public sealed class PlaidService(
    PlaidAccessGuard plaidAccess,
    BudgetAccessGuard budgetAccess,
    IPlaidItemRepository items,
    IBudgetProfileRepository profiles,
    IPlaidClient plaid,
    ICryptoService crypto,
    IOptions<AuthOptions> options,
    PlaidItemRemoval removal,
    PlaidPaymentMethodSync paymentMethodSync,
    PlaidItemSync itemSync,
    ILogger<PlaidService> logger,
    IUserRepository users,
    ITransactionRepository transactions)
{
    public async Task<PlaidLinkToken> CreateLinkToken(Guid userId, Guid budgetProfileId, Guid? connectionId, string redirectUri, CancellationToken ct)
    {
        await plaidAccess.RequireUsAsync(userId, ct);
        await plaidAccess.RequireProOrLifetimeAsync(userId, ct);
        await budgetAccess.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);

        var updateAccessToken = "";
        if (connectionId is { } existingId)
        {
            var item = await items.GetByIdAsync(existingId, ct);
            if (item.UserId != userId)
            {
                throw new ForbiddenException("access denied");
            }

            // Hard error, not swallowed — update mode needs a real access token.
            updateAccessToken = crypto.Decrypt(item.AccessToken, options.Value.EncryptionKey);
        }

        var days = updateAccessToken == "" ? await HistoryDaysAsync(budgetProfileId, ct) : 0;
        return await plaid.CreateLinkTokenAsync(userId.ToString(), updateAccessToken, redirectUri, days, ct);
    }

    public async Task DisconnectPlaid(Guid userId, Guid connectionId, CancellationToken ct)
    {
        await plaidAccess.RequireUsAsync(userId, ct);
        var item = await items.GetByIdAsync(connectionId, ct);
        if (item.UserId != userId)
        {
            throw new ForbiddenException("access denied");
        }

        if (!await removal.RemoveAsync(item, ct))
        {
            // Saying "disconnected" while the bank link is still live would be a lie; the user retries.
            throw new AppValidationException("Couldn't disconnect from your bank right now. Try again in a moment.");
        }

        await items.MarkDisconnectedAsync(connectionId, "user", DateTimeOffset.UtcNow, ct);
    }

    public async Task<PlaidConnectionDto> ExchangePublicToken(Guid userId, Guid budgetProfileId, string publicToken, CancellationToken ct)
    {
        await plaidAccess.RequireUsAsync(userId, ct);
        await plaidAccess.RequireProOrLifetimeAsync(userId, ct);
        await budgetAccess.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);

        var exchanged = await plaid.ExchangePublicTokenAsync(publicToken, ct);
        var encryptedToken = crypto.Encrypt(exchanged.AccessToken, options.Value.EncryptionKey);

        var accounts = new List<PlaidLinkedAccount>();
        var institutionId = "";
        try
        {
            var result = await plaid.GetAccountsAsync(exchanged.AccessToken, ct);
            accounts = result.Accounts;
            institutionId = result.InstitutionId;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "plaid.get_accounts_failed item_id={ItemId}", exchanged.ItemId);
        }

        string? institutionName = null;
        if (!string.IsNullOrEmpty(institutionId))
        {
            try
            {
                var name = await plaid.GetInstitutionNameAsync(institutionId, ct);
                if (!string.IsNullOrEmpty(name))
                {
                    institutionName = name;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "plaid.get_institution_name_failed institution_id={InstitutionId}", institutionId);
            }
        }

        await RejectIfInstitutionAlreadyLinkedAsync(userId, budgetProfileId, exchanged, institutionId, ct);

        var item = await items.CreateAsync(new PlaidItem
        {
            UserId = userId,
            BudgetProfileId = budgetProfileId,
            AccessToken = encryptedToken,
            ItemId = exchanged.ItemId,
            InstitutionId = string.IsNullOrEmpty(institutionId) ? null : institutionId,
            InstitutionName = institutionName,
        }, ct);

        var created = await paymentMethodSync.CreateMissingPaymentMethodsAsync(item, userId, accounts, ct);
        await paymentMethodSync.ApplyBalancesAsync(item, accounts, ct);
        logger.LogInformation(
            "plaid.item_connected plaid_item_id={PlaidItemId} item_id={ItemId} institution={InstitutionName} user_id={UserId} payment_methods_created={PaymentMethodsCreated}",
            item.Id, item.ItemId, institutionName ?? "", userId, created);

        // Awaited so transactions are there when the app reloads, and so the instance stays alive to finish.
        await itemSync.SyncItemAsync(item.Id);

        return PlaidConnectionMapping.ToDto(item);
    }

    public async Task<GetPlaidConnectionsResult> GetPlaidConnections(Guid userId, Guid? budgetProfileId, CancellationToken ct)
    {
        await plaidAccess.RequireUsAsync(userId, ct);
        var now = DateTime.UtcNow;

        List<PlaidConnectionDto> connections;
        if (budgetProfileId is { } profileId)
        {
            await budgetAccess.EnsureMemberForbiddenAsync(profileId, userId, ct);
            // Inactivity disconnects stay listed for 30 days so members see why and the owner can reconnect (#141).
            var rows = await items.ListActiveWithOwnerByBudgetProfileAsync(profileId, ct, DateTimeOffset.UtcNow.AddDays(-30)) ?? [];
            connections = rows.Select(row =>
            {
                var isOwner = row.Item.UserId == userId;
                // Only the owner can act on a resync.
                var resyncAvailableAt = isOwner ? PlaidConnectionRules.ResyncAvailableAt(row.Item, now) : null;
                return PlaidConnectionMapping.ToDto(row.Item, row.OwnerName, isOwner, row.OwnerPlan != "free", resyncAvailableAt, row.OwnerLastActiveAt);
            }).ToList();
            connections = await AddAccountDetailsAsync(profileId, connections, ct);
        }
        else
        {
            // Disconnected links are history, kept for the transactions they imported, not connections (#139).
            var itemList = (await items.ListByUserIdAsync(userId, ct) ?? []).Where(i => i.Status != "disconnected").ToList();
            var caller = await users.GetByIdAsync(userId, ct);
            var ownerName = UserDisplayRules.DisplayName(caller);
            connections = itemList
                .Select(item => PlaidConnectionMapping.ToDto(
                    item, ownerName, true, caller.Plan != "free", PlaidConnectionRules.ResyncAvailableAt(item, now)))
                .ToList();
        }

        // Best-effort — a broken warning shouldn't break the whole screen.
        List<BudgetSyncWarningDto> warnings;
        try
        {
            var rows = await items.ListUnsyncableForUserAsync(userId, ct);
            warnings = rows
                .Select(r => new BudgetSyncWarningDto(r.BudgetProfileId, r.BudgetName, r.MemberName, r.ConnectionCount, r.MemberUserId == userId))
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.list_sync_warnings_failed user_id={UserId}", userId);
            warnings = [];
        }

        return new GetPlaidConnectionsResult(connections, warnings);
    }

    /// <summary>Best-effort: a failed lookup leaves the list without accounts rather than breaking the screen.</summary>
    private async Task<List<PlaidConnectionDto>> AddAccountDetailsAsync(Guid profileId, List<PlaidConnectionDto> connections, CancellationToken ct)
    {
        try
        {
            var accounts = await items.ListAccountsByBudgetProfileAsync(profileId, ct) ?? [];
            var history = await items.ListHistoryStartByBudgetProfileAsync(profileId, ct) ?? [];
            var result = PlaidConnectionMapping.WithAccounts(connections, accounts, history);
            foreach (var c in result.Where(c => c.SharesAccountsWith is { Count: > 0 }))
            {
                logger.LogInformation(
                    "plaid.duplicate_accounts budget_profile_id={BudgetProfileId} plaid_item_id={PlaidItemId} shares_with={SharesWith}",
                    profileId, c.Id, string.Join(",", c.SharesAccountsWith!));
            }
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.list_account_details_failed budget_profile_id={BudgetProfileId}", profileId);
            return connections;
        }
    }

    /// <summary>Payload is already signature-verified and deserialized by the endpoint — this handler only routes it.</summary>
    public async Task HandlePlaidWebhook(WebhookBase payload, CancellationToken ct)
    {
        switch (payload)
        {
            case SyncUpdatesAvailableWebhook sync:
                await HandleSyncUpdatesAvailableAsync(sync.ItemId, ct);
                break;

            case ItemErrorWebhook error:
                await HandleItemErrorAsync(error.ItemId, ct);
                break;

            default:
                logger.LogInformation(
                    "plaid.webhook.ignored webhook_type={WebhookType} webhook_code={WebhookCode}",
                    payload.WebhookType, payload.WebhookCode);
                break;
        }
    }

    public async Task<PlaidConnectionDto> RefreshPlaidAccounts(Guid userId, Guid connectionId, CancellationToken ct)
    {
        await plaidAccess.RequireUsAsync(userId, ct);
        var item = await items.GetByIdAsync(connectionId, ct);
        if (item.UserId != userId)
        {
            throw new ForbiddenException("access denied");
        }

        var accessToken = crypto.Decrypt(item.AccessToken, options.Value.EncryptionKey);
        var result = await plaid.GetAccountsAsync(accessToken, ct);

        var created = await paymentMethodSync.CreateMissingPaymentMethodsAsync(item, userId, result.Accounts, ct);
        await paymentMethodSync.ApplyBalancesAsync(item, result.Accounts, ct);

        var stillPresent = result.Accounts.Select(a => a.PlaidAccountId).ToHashSet();
        var deactivated = 0;
        try
        {
            var existingMethods = await transactions.ListActivePaymentMethodsByPlaidItemIdAsync(item.Id, ct);
            foreach (var pm in existingMethods)
            {
                if (pm.PlaidAccountId is null || stillPresent.Contains(pm.PlaidAccountId))
                {
                    continue;
                }

                try
                {
                    await transactions.DeactivatePaymentMethodAsync(pm.Id, ct);
                    logger.LogInformation("plaid.refresh_deactivated_payment_method name={Name} plaid_item_id={PlaidItemId}", pm.Name, item.Id);
                    deactivated++;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "plaid.refresh_deactivate_payment_method_failed payment_method_id={PaymentMethodId} plaid_item_id={PlaidItemId}", pm.Id, item.Id);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.refresh_list_payment_methods_failed plaid_item_id={PlaidItemId}", item.Id);
        }

        logger.LogInformation(
            "plaid.item_refreshed plaid_item_id={PlaidItemId} item_id={ItemId} payment_methods_created={Created} payment_methods_deactivated={Deactivated}",
            item.Id, item.ItemId, created, deactivated);

        return PlaidConnectionMapping.ToDto(item);
    }

    public async Task<PlaidConnectionDto> ResyncPlaidConnection(Guid userId, Guid connectionId, CancellationToken ct)
    {
        await plaidAccess.RequireUsAsync(userId, ct);
        var item = await items.GetByIdAsync(connectionId, ct);
        if (item.UserId != userId)
        {
            throw new ForbiddenException("only the member who linked this connection can resync it");
        }

        if (item.Status == "disconnected")
        {
            throw new AppValidationException("this connection is disconnected — reconnect it to import transactions again");
        }

        // A resync for a free-tier owner would clear the cursor and import nothing.
        var owner = await plaidAccess.RequireProOrLifetimeAsync(userId, ct);

        if (PlaidConnectionRules.ResyncAvailableAt(item, DateTime.UtcNow) is { } nextAvailable)
        {
            throw new AppValidationException(
                $"this connection was already resynced recently — the next one is available after {nextAvailable.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture)}");
        }

        var reset = await items.ResetCursorAsync(connectionId, ct);
        logger.LogInformation("plaid.resync_requested plaid_item_id={PlaidItemId} user_id={UserId}", reset.Id, userId);

        // Awaited: a detached full-history replay is throttled and then killed once this request ends.
        await itemSync.SyncItemAsync(reset.Id);

        var ownerName = UserDisplayRules.DisplayName(owner);
        return PlaidConnectionMapping.ToDto(reset, ownerName, true, true, PlaidConnectionRules.ResyncAvailableAt(reset, DateTime.UtcNow));
    }

    public async Task<PlaidConnectionDto> SyncPlaidConnection(Guid userId, Guid connectionId, CancellationToken ct)
    {
        await plaidAccess.RequireUsAsync(userId, ct);
        var item = await items.GetByIdAsync(connectionId, ct);
        if (item.UserId != userId)
        {
            throw new ForbiddenException("only the member who linked this connection can sync it");
        }

        if (item.Status == "disconnected")
        {
            throw new AppValidationException("this connection is disconnected — reconnect it to import transactions again");
        }

        var owner = await plaidAccess.RequireProOrLifetimeAsync(userId, ct);

        logger.LogInformation("plaid.sync_now_requested plaid_item_id={PlaidItemId} user_id={UserId}", item.Id, userId);
        if (!await itemSync.SyncItemAsync(item.Id))
        {
            // The failure itself is already logged with its cause by PlaidItemSync.
            throw new InvalidOperationException("the sync did not finish — try again in a moment");
        }

        var synced = await items.GetByIdAsync(item.Id, ct);
        return PlaidConnectionMapping.ToDto(synced, UserDisplayRules.DisplayName(owner), true, true, PlaidConnectionRules.ResyncAvailableAt(synced, DateTime.UtcNow));
    }

    

    /// <summary>History a new link should ask for: back to the budget's oldest period, within Plaid's 730-day cap, never less than its 90-day default.</summary>
    internal async Task<int> HistoryDaysAsync(Guid budgetProfileId, CancellationToken ct)
    {
        var periods = await profiles.ListPeriodsAsync(budgetProfileId, ct) ?? [];
        if (periods.Count == 0) return 0;
        var oldest = periods.Min(p => p.StartDate);
        var days = DateOnly.FromDateTime(DateTime.UtcNow).DayNumber - oldest.DayNumber + 7;
        return Math.Clamp(days, 90, 730);
    }

    

    /// <summary>A second link to a bank this user already has on the budget would import its history twice. Drop the new item at Plaid and point to Manage accounts instead.</summary>
    private async Task RejectIfInstitutionAlreadyLinkedAsync(Guid userId, Guid budgetProfileId, PlaidExchangedToken exchanged, string institutionId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(institutionId)) return;

        var existing = (await items.ListByUserIdAsync(userId, ct) ?? [])
            .FirstOrDefault(i => i.BudgetProfileId == budgetProfileId && i.Status != "disconnected" && i.InstitutionId == institutionId);
        if (existing is null) return;

        logger.LogWarning(
            "plaid.connect_rejected_institution_already_linked plaid_item_id={PlaidItemId} new_item_id={ItemId} institution_id={InstitutionId} user_id={UserId}",
            existing.Id, exchanged.ItemId, institutionId, userId);
        try
        {
            await plaid.RemoveItemAsync(exchanged.AccessToken, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.remove_rejected_item_failed new_item_id={ItemId}", exchanged.ItemId);
        }
        throw new AppValidationException("This bank is already connected. Use Manage accounts on it to add more accounts.");
    }

    

    private async Task HandleSyncUpdatesAvailableAsync(string itemId, CancellationToken ct)
    {
        var item = await items.GetByItemIdAsync(itemId, ct);
        if (item is null)
        {
            logger.LogWarning("plaid.webhook.unknown_item item_id={ItemId} webhook_code=SYNC_UPDATES_AVAILABLE", itemId);
            return;
        }

        if (item.Status == "disconnected")
        {
            logger.LogInformation("plaid.webhook.ignored_disconnected plaid_item_id={PlaidItemId} item_id={ItemId} webhook_code=SYNC_UPDATES_AVAILABLE", item.Id, itemId);
            return;
        }

        // Awaited so the instance keeps its CPU until the sync finishes; a Plaid retry of a slow reply joins the run already going.
        logger.LogInformation("plaid.webhook.sync_requested plaid_item_id={PlaidItemId} item_id={ItemId}", item.Id, itemId);
        await itemSync.SyncItemAsync(item.Id);
        logger.LogInformation("plaid.webhook.sync_finished plaid_item_id={PlaidItemId} item_id={ItemId}", item.Id, itemId);
    }

    private async Task HandleItemErrorAsync(string itemId, CancellationToken ct)
    {
        var item = await items.GetByItemIdAsync(itemId, ct);
        if (item is null)
        {
            logger.LogWarning("plaid.webhook.unknown_item item_id={ItemId} webhook_code=ERROR", itemId);
            return;
        }

        if (item.Status == "disconnected")
        {
            logger.LogInformation("plaid.webhook.ignored_disconnected plaid_item_id={PlaidItemId} item_id={ItemId} webhook_code=ERROR", item.Id, itemId);
            return;
        }

        logger.LogWarning("plaid.webhook.item_error plaid_item_id={PlaidItemId} item_id={ItemId}", item.Id, itemId);
        await items.UpdateStatusAsync(item.Id, "error", ct);
    }
}

/// <summary>Mirrors Go's PlaidService.CreateLinkToken exactly, including requireUS/requireProOrLifetime running before the membership check.</summary>

/// <summary>Removes the connection at Plaid, then marks it disconnected. If Plaid refuses, the connection stays as it was and the caller is told, so "disconnected" never hides a live bank link.</summary>

/// <summary>Mirrors Go's PlaidService.ExchangePublicToken. GetAccounts/GetInstitutionName failures are swallowed — the item is already stored, and payment methods can be created later via RefreshPlaidAccounts.</summary>

public sealed record GetPlaidConnectionsResult(List<PlaidConnectionDto> Connections, List<BudgetSyncWarningDto> Warnings);

/// <summary>Mirrors Go's PlaidService.GetConnections + ListSyncWarnings, combined the way the handler already does on the Go side.</summary>

/// <summary>
/// Dispatches a verified Plaid webhook to the matching action. Always
/// "succeeds" — an unrecognized webhook or one naming an item we don't know
/// is logged and no-op'd, never thrown; the endpoint always returns 200 to
/// Plaid regardless (only an unverifiable signature, checked before this
/// handler runs, should produce a non-200 — see Plaid's own retry guidance).
/// </summary>

/// <summary>Mirrors Go's PlaidService.RefreshAccounts. Unlike ExchangePublicToken, decrypt/GetAccounts failures here are hard errors.</summary>

/// <summary>Mirrors Go's PlaidService.ResyncConnection — the immediate sync this fires is the whole point, not just clearing the cursor.</summary>

/// <summary>"Sync now": the owner re-runs a sync from the connection's current cursor. Unlike resync it clears nothing and has no cooldown.</summary>
