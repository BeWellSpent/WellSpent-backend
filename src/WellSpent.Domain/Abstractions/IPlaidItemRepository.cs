using WellSpent.Domain.Entities;

namespace WellSpent.Domain.Abstractions;

/// <summary>Mirrors Go's ListActivePlaidItemsWithOwnerByBudgetProfileRow.</summary>
public sealed record PlaidItemWithOwnerRow(PlaidItem Item, string OwnerName, string OwnerPlan, DateTimeOffset? OwnerLastActiveAt = null);

/// <summary>One active account (payment method) a live connection carries.</summary>
public sealed record PlaidItemAccountRow(Guid PlaidItemId, Guid PaymentMethodId, string Name);

/// <summary>The earliest bank-imported transaction date a connection delivered.</summary>
public sealed record PlaidItemHistoryRow(Guid PlaidItemId, DateOnly EarliestDate);

/// <summary>A live connection and its owner, for the daily inactivity check.</summary>
public sealed record InactivityCandidateRow(PlaidItem Item, User Owner);

/// <summary>Mirrors Go's ListUnsyncableConnectionsForUserRow.</summary>
public sealed record UnsyncableConnectionRow(Guid BudgetProfileId, string BudgetName, Guid MemberUserId, string MemberName, int ConnectionCount);

public interface IPlaidItemRepository
{
    Task<PlaidItem> CreateAsync(PlaidItem item, CancellationToken ct);

    Task<PlaidItem> GetByIdAsync(Guid id, CancellationToken ct);

    /// <summary>Looks up by Plaid's own item_id string — all a webhook payload carries. Null (not throw) when unknown: an unrecognized item on a webhook is an expected case the caller logs and no-ops on, not an error.</summary>
    Task<PlaidItem?> GetByItemIdAsync(string itemId, CancellationToken ct);

    Task<List<PlaidItem>> ListByUserIdAsync(Guid userId, CancellationToken ct);

    /// <summary>Every non-disconnected item regardless of owner/profile — used only by the one-off webhook backfill (WellSpent.Jobs.PlaidSync --backfill-webhooks).</summary>
    Task<List<PlaidItem>> ListNonDisconnectedAsync(CancellationToken ct);

    /// <summary>Every live (non-disconnected) connection on a budget, plus ones disconnected for inactivity since <paramref name="recentSince"/> that no newer link to the same bank by the same owner replaced, each with its owner's display name, plan and last activity.</summary>
    Task<List<PlaidItemWithOwnerRow>> ListActiveWithOwnerByBudgetProfileAsync(Guid profileId, CancellationToken ct, DateTimeOffset? recentSince = null);

    /// <summary>Active accounts of every live connection on a budget, by account name.</summary>
    Task<List<PlaidItemAccountRow>> ListAccountsByBudgetProfileAsync(Guid profileId, CancellationToken ct);

    /// <summary>Earliest imported bank transaction date per live connection on a budget; a connection with no imports is absent.</summary>
    Task<List<PlaidItemHistoryRow>> ListHistoryStartByBudgetProfileAsync(Guid profileId, CancellationToken ct);

    /// <summary>Every live (non-disconnected) connection with its owner.</summary>
    Task<List<InactivityCandidateRow>> ListForInactivityCheckAsync(CancellationToken ct);

    /// <summary>Records how far the owner's inactivity notices have gone (0 clears them).</summary>
    Task SetInactivityNoticeAsync(Guid id, int stage, DateTimeOffset? at, CancellationToken ct);

    /// <summary>Marks a link disconnected with why and when. Final: nothing brings it back.</summary>
    Task MarkDisconnectedAsync(Guid id, string reason, DateTimeOffset at, CancellationToken ct);

    /// <summary>Budgets the caller owns or belongs to whose connections are being skipped by the sync job because their owner is on the free plan.</summary>
    Task<List<UnsyncableConnectionRow>> ListUnsyncableForUserAsync(Guid userId, CancellationToken ct);

    Task<PlaidItem> UpdateStatusAsync(Guid id, string status, CancellationToken ct);

    /// <summary>Clears cursor and LastSyncedAt, stamps LastManualResyncAt, resets status to active — all atomically.</summary>
    Task<PlaidItem> ResetCursorAsync(Guid id, CancellationToken ct);

    /// <summary>Active-or-errored items due for a sync, excluding budgets with no live period.</summary>
    Task<List<PlaidItem>> ListActiveForSyncAsync(CancellationToken ct);

    /// <summary>Same as ListActiveForSyncAsync but scoped to one profile, no cooldown — used by cycle-budgets (B7).</summary>
    Task<List<PlaidItem>> ListActiveForProfileSyncAsync(Guid profileId, CancellationToken ct);

    /// <summary>Only called after a successful sync, so it also clears a prior 'error' status back to 'active'.</summary>
    Task<PlaidItem> UpdateSyncAsync(Guid id, string cursor, CancellationToken ct);
}
