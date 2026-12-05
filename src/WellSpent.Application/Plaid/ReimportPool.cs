using WellSpent.Domain.Abstractions;

namespace WellSpent.Application.Plaid;

/// <summary>
/// The rows already on an account, as a count per purchase (date, amount, name). A new connection brings the
/// history in under new ids; each incoming row that matches an unconsumed existing one is that same purchase seen
/// again and is skipped, one for one, so a real repeat purchase still imports as many times as it happened.
/// The flow is not part of the match: it is what a user or a newer release may have changed on the older copy. Existing rows whose own id is in the incoming batch are left out: those are matched by id, never by purchase.
/// </summary>
public sealed class ReimportPool
{
    private readonly Dictionary<(DateOnly, decimal, string), int> _counts = [];

    public static ReimportPool Build(IEnumerable<PlaidRowKey> existing, IReadOnlySet<string> incomingIds)
    {
        var pool = new ReimportPool();
        foreach (var row in existing.Where(r => !incomingIds.Contains(r.PlaidTransactionId)))
        {
            var key = Key(row.Date, row.Amount, row.Name);
            pool._counts[key] = pool._counts.GetValueOrDefault(key) + 1;
        }
        return pool;
    }

    public bool TryConsume(DateOnly date, decimal amount, string? name)
    {
        var key = Key(date, amount, name ?? "");
        if (_counts.GetValueOrDefault(key) <= 0) return false;
        _counts[key]--;
        return true;
    }

    private static (DateOnly, decimal, string) Key(DateOnly date, decimal amount, string name) => (date, amount, name);
}
