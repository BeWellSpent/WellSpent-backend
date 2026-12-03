using WellSpent.Domain.Entities;

namespace WellSpent.Application.Reports;

/// <summary>
/// How much was paid toward cards, counting each payment once. A card payment is usually two rows: the money
/// leaving the paying account and the same amount arriving on the card. They pair the way the Payments tab pairs
/// them (equal and opposite, different payment methods, within <see cref="WindowDays"/> days), and a pair is one
/// payment. A row that finds no partner is a payment of its own, since the other side is not linked.
/// </summary>
public static class PaymentCounting
{
    public const int WindowDays = 5;

    /// <summary>The total paid, from the payment-flow rows given (excluded rows are skipped). An unpaired row that is money
    /// arriving on a non-card account is a payment coming back, so it lowers the total; the result is never below zero.</summary>
    public static decimal Total(IEnumerable<Transaction> rows, IReadOnlySet<Guid>? creditMethodIds = null)
    {
        var payments = rows.Where(t => !t.IsExcluded && t.Amount != 0).ToList();
        var outflows = payments.Where(t => t.Amount > 0).ToList();
        var inflows = payments.Where(t => t.Amount < 0).ToList();

        var candidates = new List<(Transaction Out, Transaction In, int Days)>();
        foreach (var o in outflows)
            foreach (var i in inflows)
            {
                if (o.Amount != -i.Amount || o.PaymentMethodId == i.PaymentMethodId) continue;
                var days = o.Date is { } od && i.Date is { } id ? Math.Abs(od.DayNumber - id.DayNumber) : 0;
                if (days <= WindowDays) candidates.Add((o, i, days));
            }

        var used = new HashSet<Guid>();
        decimal total = 0;
        foreach (var c in candidates.OrderBy(c => c.Days).ThenBy(c => c.Out.Id).ThenBy(c => c.In.Id))
        {
            if (used.Contains(c.Out.Id) || used.Contains(c.In.Id)) continue;
            used.Add(c.Out.Id);
            used.Add(c.In.Id);
            total += c.Out.Amount; // one payment, at the amount that left the paying account
        }

        foreach (var o in outflows.Where(o => !used.Contains(o.Id))) total += o.Amount;
        foreach (var i in inflows.Where(i => !used.Contains(i.Id)))
        {
            var onCard = creditMethodIds is null || i.PaymentMethodId is not { } id || creditMethodIds.Contains(id);
            total += onCard ? -i.Amount : i.Amount; // received by a card: a payment; money back on an account: a return
        }
        return Math.Max(0, total);
    }
}
