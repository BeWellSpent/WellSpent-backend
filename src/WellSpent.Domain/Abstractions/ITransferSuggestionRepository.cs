using WellSpent.Domain.Entities;

namespace WellSpent.Domain.Abstractions;

public interface ITransferSuggestionRepository
{
    /// <summary>Transfer rows in the budget that are counted and have never been in a suggestion.</summary>
    Task<List<Transaction>> ListUnsuggestedTransfersAsync(Guid budgetProfileId, CancellationToken ct);

    Task CreateAsync(IEnumerable<TransferSuggestion> suggestions, CancellationToken ct);

    Task<List<TransferSuggestion>> ListPendingAsync(Guid budgetProfileId, CancellationToken ct);

    Task<TransferSuggestion> GetAsync(Guid id, CancellationToken ct);

    Task<List<Transaction>> ListTransactionsAsync(IEnumerable<Guid> ids, CancellationToken ct);

    Task MarkResolvedAsync(Guid id, string resolution, Guid resolvedBy, CancellationToken ct);
}
