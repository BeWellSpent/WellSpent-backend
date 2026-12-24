using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Plaid;

public sealed record PlaidConnectionDto(
    Guid Id, string InstitutionId, string InstitutionName, string Status,
    DateTime? LastSyncedAt, Guid BudgetProfileId, string OwnerName, bool IsOwner,
    bool SyncEnabled, DateTime? ResyncAvailableAt,
    bool PausedForInactivity = false, DateTimeOffset? InactiveSince = null, string? DisconnectReason = null, DateTimeOffset? DisconnectedAt = null,
    List<PlaidConnectionAccountDto>? Accounts = null, DateOnly? HistoryFrom = null, List<Guid>? SharesAccountsWith = null);

public sealed record PlaidConnectionAccountDto(Guid PaymentMethodId, string Name);

/// <summary>Aggregate, not the connections themselves — other members shouldn't see which institutions someone banks with.</summary>
public sealed record BudgetSyncWarningDto(Guid BudgetProfileId, string BudgetName, string MemberName, int ConnectionCount, bool IsCurrentUser);

/// <summary>Mirrors internal/service/plaid_service.go's resyncAvailableAt exactly.</summary>
public static class PlaidConnectionRules
{
    private static readonly TimeSpan ManualResyncCooldown = TimeSpan.FromHours(24);

    /// <summary>Returns when the next manual resync is allowed, or null if one is allowed right now.</summary>
    public static DateTime? ResyncAvailableAt(PlaidItem item, DateTime now)
    {
        if (item.LastManualResyncAt is not { } last)
        {
            return null;
        }

        var next = last.Add(ManualResyncCooldown);
        return now < next ? next : null;
    }
}

public static class PlaidConnectionMapping
{
    /// <summary>Fills the budget list's per-connection extras: accounts, import start, and other live connections carrying a same-named account.</summary>
    public static List<PlaidConnectionDto> WithAccounts(
        List<PlaidConnectionDto> connections, List<PlaidItemAccountRow> accounts, List<PlaidItemHistoryRow> history)
    {
        var byItem = accounts.GroupBy(a => a.PlaidItemId).ToDictionary(g => g.Key, g => g.ToList());
        var start = history.ToDictionary(h => h.PlaidItemId, h => h.EarliestDate);
        // An account name carries its last four digits, so equal names on two live links are the same account.
        var owners = accounts.GroupBy(a => a.Name.Trim().ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.Select(a => a.PlaidItemId).Distinct().ToList());
        return connections.Select(c =>
        {
            var mine = byItem.GetValueOrDefault(c.Id) ?? [];
            var shares = mine.SelectMany(a => owners[a.Name.Trim().ToLowerInvariant()]).Where(id => id != c.Id).Distinct().ToList();
            return c with
            {
                Accounts = mine.Select(a => new PlaidConnectionAccountDto(a.PaymentMethodId, a.Name)).ToList(),
                HistoryFrom = start.TryGetValue(c.Id, out var d) ? d : null,
                SharesAccountsWith = shares,
            };
        }).ToList();
    }

    /// <summary>Bare item, no owner context — mirrors Go's toProtoPlaidConnection; both clients refetch the list instead of rendering this.</summary>
    public static PlaidConnectionDto ToDto(PlaidItem item) =>
        new(item.Id, item.InstitutionId ?? "", item.InstitutionName ?? "", item.Status,
            item.LastSyncedAt, item.BudgetProfileId, "", false, false, null);

    /// <summary>Adds the per-caller fields that only make sense once a budget's connections from several members appear in one list.</summary>
    public static PlaidConnectionDto ToDto(PlaidItem item, string ownerName, bool isOwner, bool syncEnabled, DateTime? resyncAvailableAt,
        DateTimeOffset? ownerLastActiveAt = null, DateTimeOffset? now = null)
    {
        var paused = item.Status != "disconnected" && PlaidSyncEngine.IsInactive(ownerLastActiveAt, now ?? DateTimeOffset.UtcNow);
        var inactivityDisconnect = item.DisconnectReason == "inactivity";
        return new(item.Id, item.InstitutionId ?? "", item.InstitutionName ?? "", item.Status,
            item.LastSyncedAt, item.BudgetProfileId, ownerName, isOwner, syncEnabled, resyncAvailableAt,
            paused, paused || inactivityDisconnect ? ownerLastActiveAt : null, item.DisconnectReason, item.DisconnectedAt);
    }
}
