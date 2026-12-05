using Microsoft.EntityFrameworkCore;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Infrastructure.Persistence;

public sealed class TransferSuggestionRepository(WellSpentDbContext db) : ITransferSuggestionRepository
{
    public async Task<List<Transaction>> ListUnsuggestedTransfersAsync(Guid budgetProfileId, CancellationToken ct) =>
        await db.Transactions.AsNoTracking()
            .Where(t => t.Flow == TransactionFlow.Transfer && !t.IsExcluded && t.Date != null
                && db.BudgetPeriods.Any(p => p.Id == t.BudgetPeriodId && p.BudgetProfileId == budgetProfileId)
                && !db.TransferSuggestionTransactions.Any(i => i.TransactionId == t.Id))
            .ToListAsync(ct);

    public async Task CreateAsync(IEnumerable<TransferSuggestion> suggestions, CancellationToken ct)
    {
        db.TransferSuggestions.AddRange(suggestions);
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<TransferSuggestion>> ListPendingAsync(Guid budgetProfileId, CancellationToken ct) =>
        await db.TransferSuggestions.AsNoTracking().Include(s => s.Items)
            .Where(s => s.BudgetProfileId == budgetProfileId && s.Status == TransferSuggestion.Pending)
            .OrderByDescending(s => s.CreatedAt).ToListAsync(ct);

    public async Task<TransferSuggestion> GetAsync(Guid id, CancellationToken ct) =>
        await db.TransferSuggestions.Include(s => s.Items).FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw new NotFoundException("transfer_suggestion", id.ToString());

    public async Task<List<Transaction>> ListTransactionsAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.ToList();
        return await db.Transactions.AsNoTracking().Where(t => list.Contains(t.Id)).ToListAsync(ct);
    }

    public async Task MarkResolvedAsync(Guid id, string resolution, Guid resolvedBy, CancellationToken ct) =>
        await db.TransferSuggestions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, TransferSuggestion.Resolved).SetProperty(x => x.Resolution, resolution)
            .SetProperty(x => x.ResolvedAt, DateTimeOffset.UtcNow).SetProperty(x => x.ResolvedBy, resolvedBy), ct);
}
