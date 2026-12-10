using System.Text.RegularExpressions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.TransferSuggestions;

public sealed record SuggestionDraft(string Kind, string? Direction, string Description, List<Guid> TransactionIds);

/// <summary>
/// Which transfers are worth asking the user about. A pair is two rows with the same amount, one in and one out,
/// within <see cref="WindowDays"/> days, on any accounts; what is left is grouped by description, and a group is asked
/// about when its total, or any one row, reaches <see cref="GroupFloor"/>. Pure, so each rule is testable on its own.
/// </summary>
public static partial class TransferSuggestionDetector
{
    public const int WindowDays = 5;
    public const decimal GroupFloor = 500m;

    public static List<SuggestionDraft> Detect(IReadOnlyList<Transaction> rows)
    {
        var usable = rows.Where(t => t.Amount != 0 && t.Date is not null).ToList();
        var used = new HashSet<Guid>();
        var drafts = new List<SuggestionDraft>();

        // Pairs: a shared bank reference first, then nearest dates, then two different accounts over one, so each row goes to its real mirror.
        var candidates = new List<(Transaction Out, Transaction In, int Gap)>();
        foreach (var bucket in usable.GroupBy(t => Math.Abs(t.Amount)))
        {
            var outs = bucket.Where(t => t.Amount > 0).ToList();
            var ins = bucket.Where(t => t.Amount < 0).ToList();
            foreach (var o in outs)
                foreach (var i in ins)
                {
                    var gap = Math.Abs(o.Date!.Value.DayNumber - i.Date!.Value.DayNumber);
                    if (gap <= WindowDays) candidates.Add((o, i, gap));
                }
        }
        foreach (var c in candidates
            .OrderByDescending(c => SharesReference(c.Out, c.In))
            .ThenBy(c => c.Gap)
            .ThenByDescending(c => c.Out.PaymentMethodId != c.In.PaymentMethodId)
            .ThenBy(c => c.Out.Date).ThenBy(c => c.Out.Id).ThenBy(c => c.In.Id))
        {
            if (used.Contains(c.Out.Id) || used.Contains(c.In.Id)) continue;
            used.Add(c.Out.Id);
            used.Add(c.In.Id);
            drafts.Add(new SuggestionDraft(TransferSuggestion.Pair, null, c.In.Name ?? "", [c.Out.Id, c.In.Id]));
        }

        // Groups: what has no mirror, by direction and description.
        foreach (var group in usable.Where(t => !used.Contains(t.Id)).GroupBy(t => (In: t.Amount < 0, Key: Normalize(t.Name))))
        {
            var total = group.Sum(t => Math.Abs(t.Amount));
            var biggest = group.Max(t => Math.Abs(t.Amount));
            if (total < GroupFloor && biggest < GroupFloor) continue;
            var ordered = group.OrderBy(t => t.Date).ThenBy(t => t.Id).ToList();
            drafts.Add(new SuggestionDraft(TransferSuggestion.Group, group.Key.In ? "in" : "out", ordered[0].Name ?? "", ordered.Select(t => t.Id).ToList()));
        }
        return drafts;
    }

    /// <summary>Both rows quote the same bank "transaction#", as the two halves of an own-account transfer do.</summary>
    private static bool SharesReference(Transaction a, Transaction b) =>
        Reference().Match(a.Name ?? "") is { Success: true } ra && Reference().Match(b.Name ?? "") is { Success: true } rb
        && ra.Groups[1].Value == rb.Groups[1].Value;

    /// <summary>The description without digits, punctuation or case, so "Transfer from SAV ...1234" and "...5678" are one thing.</summary>
    public static string Normalize(string? name) =>
        Spaces().Replace(NonLetters().Replace((name ?? "").ToLowerInvariant(), " "), " ").Trim();

    [GeneratedRegex(@"transaction\s*#\s*:?\s*(\d{6,})", RegexOptions.IgnoreCase)] private static partial Regex Reference();
    [GeneratedRegex("[^a-z]+")] private static partial Regex NonLetters();
    [GeneratedRegex(" {2,}")] private static partial Regex Spaces();
}
