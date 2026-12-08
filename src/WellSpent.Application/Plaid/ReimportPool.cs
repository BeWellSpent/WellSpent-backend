using WellSpent.Domain.Abstractions;

namespace WellSpent.Application.Plaid;

/// <summary>
/// The rows already on an account. A new connection brings the history in under new ids; each incoming row that
/// matches an unconsumed existing one is that same purchase seen again and is skipped, one for one, so a real repeat
/// purchase still imports as many times as it happened. An exact (date, amount, name) match wins; failing that, the
/// nearest unconsumed row with the same amount within <see cref="DateSlackDays"/> days, because a matched bill's
/// copy is renamed and the bank can date the same movement a day or two apart (issue #147).
/// The flow is not part of the match. Existing rows whose own id is in the incoming batch are left out: those are matched by id, never by purchase.
/// </summary>
public sealed class ReimportPool
{
    public const int DateSlackDays = 3;

    private sealed class Entry(DateOnly date, decimal amount, string name)
    {
        public DateOnly Date { get; } = date;
        public decimal Amount { get; } = amount;
        public string Name { get; } = name;
        public bool Used { get; set; }
    }

    private readonly List<Entry> _rows = [];

    public static ReimportPool Build(IEnumerable<PlaidRowKey> existing, IReadOnlySet<string> incomingIds)
    {
        var pool = new ReimportPool();
        pool._rows.AddRange(existing.Where(r => !incomingIds.Contains(r.PlaidTransactionId)).Select(r => new Entry(r.Date, r.Amount, r.Name)));
        return pool;
    }

    // shortcut: matches greedily in arrival order, so a near match can take a row a later exact copy wanted; counts still come out right within a re-import.
    public bool TryConsume(DateOnly date, decimal amount, string? name)
    {
        var match = _rows.FirstOrDefault(r => !r.Used && r.Date == date && r.Amount == amount && r.Name == (name ?? ""))
            ?? _rows.Where(r => !r.Used && r.Amount == amount && Math.Abs(r.Date.DayNumber - date.DayNumber) <= DateSlackDays)
                .OrderBy(r => Math.Abs(r.Date.DayNumber - date.DayNumber)).FirstOrDefault();
        if (match is null) return false;
        match.Used = true;
        return true;
    }
}
