using Microsoft.Extensions.Logging;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Transactions;

/// <summary>
/// Finds the other leg of a move between a person's own accounts: another `transfer` in the same budget
/// with the opposite, equal amount, in a different payment method, within five days. Both legs then become
/// `own_transfer`, which is neutral in both directions. A transfer to anyone else (a payment abroad, a
/// friend's Zelle) never has such a mirror, so it stays a plain transfer and keeps counting.
/// </summary>
public sealed class OwnTransferPairer(ITransactionRepository transactions, ILogger<OwnTransferPairer> logger)
{
    public const int WindowDays = 5;

    /// <summary>The nearest-dated candidate that mirrors `tx`, or null. Pure so the rule is testable without a database.</summary>
    public static Transaction? FindCounterpart(Transaction tx, IEnumerable<Transaction> candidates)
    {
        if (tx.Flow != TransactionFlow.Transfer || tx.IsExcluded || tx.PaymentMethodId is null || tx.Date is not { } date) return null;
        return candidates
            .Where(c => c.Id != tx.Id && c.Flow == TransactionFlow.Transfer && !c.IsExcluded
                && c.PaymentMethodId is not null && c.PaymentMethodId != tx.PaymentMethodId
                && c.Amount == -tx.Amount && c.Date is { } d && Math.Abs(d.DayNumber - date.DayNumber) <= WindowDays)
            .OrderBy(c => Math.Abs(c.Date!.Value.DayNumber - date.DayNumber))
            .ThenBy(c => c.Date)
            .ThenBy(c => c.Id)
            .FirstOrDefault();
    }

    /// <summary>Marks `tx` and its mirror as own transfers. Returns the mirror, or null when there is none.</summary>
    public async Task<Transaction?> TryPairAsync(Guid budgetProfileId, Transaction tx, CancellationToken ct)
    {
        if (tx.Flow != TransactionFlow.Transfer || tx.Date is not { } date || tx.Amount == 0) return null;

        var candidates = await transactions.ListTransferCandidatesAsync(
            budgetProfileId, -tx.Amount, date.AddDays(-WindowDays), date.AddDays(WindowDays), ct) ?? [];
        var mirror = FindCounterpart(tx, candidates);
        if (mirror is null) return null;

        await transactions.SetFlowAsync(tx.Id, TransactionFlow.OwnTransfer, ct);
        await transactions.SetFlowAsync(mirror.Id, TransactionFlow.OwnTransfer, ct);
        tx.Flow = TransactionFlow.OwnTransfer;
        logger.LogInformation("transfers.paired profile_id={ProfileId} tx_id={TxId} mirror_id={MirrorId} amount={Amount} date={Date} mirror_date={MirrorDate}",
            budgetProfileId, tx.Id, mirror.Id, tx.Amount, tx.Date, mirror.Date);
        return mirror;
    }
}
