using Microsoft.Extensions.Logging;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.TransferSuggestions;

/// <summary>Finds new suggestions for a budget and stores them. Never changes a transaction.</summary>
public sealed class TransferSuggestionService(ITransferSuggestionRepository suggestions, ILogger<TransferSuggestionService> logger)
{
    public async Task<int> DetectAsync(Guid budgetProfileId, CancellationToken ct)
    {
        var rows = await suggestions.ListUnsuggestedTransfersAsync(budgetProfileId, ct) ?? [];
        var drafts = TransferSuggestionDetector.Detect(rows);
        if (drafts.Count == 0) return 0;

        await suggestions.CreateAsync(drafts.Select(d => new TransferSuggestion
        {
            BudgetProfileId = budgetProfileId, Kind = d.Kind, Direction = d.Direction, Description = d.Description,
            Items = d.TransactionIds.Select(id => new TransferSuggestionTransaction { TransactionId = id }).ToList(),
        }), ct);
        logger.LogInformation("transfer_suggestions.created profile_id={ProfileId} cards={Cards} pairs={Pairs} groups={Groups}",
            budgetProfileId, drafts.Count, drafts.Count(d => d.Kind == TransferSuggestion.Pair), drafts.Count(d => d.Kind == TransferSuggestion.Group));
        return drafts.Count;
    }
}
