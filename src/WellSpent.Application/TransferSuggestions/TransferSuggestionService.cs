using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.TransferSuggestions;

/// <summary>Finds new suggestions for a budget, lists the pending ones and records the user's answer. Detecting never changes a transaction.</summary>
public sealed class TransferSuggestionService(
    BudgetAccessGuard access, ITransferSuggestionRepository suggestions, ITransactionRepository transactions,
    ILogger<TransferSuggestionService> logger)
{
    /// <summary>The flow an answer gives its rows; null leaves them as they are.</summary>
    public static string? FlowFor(TransferSuggestion s, string resolution) => resolution switch
    {
        TransferSuggestion.MyAccounts => TransactionFlow.OwnTransfer,
        TransferSuggestion.Income when s.Kind == TransferSuggestion.Group && s.Direction == "in" => TransactionFlow.Income,
        TransferSuggestion.Refund when s.Kind == TransferSuggestion.Group && s.Direction == "in" => TransactionFlow.Refund,
        TransferSuggestion.Dismiss => null,
        _ => throw new AppValidationException($"'{resolution}' is not an answer for this suggestion"),
    };

    public async Task<List<TransferSuggestionDto>> ListTransferSuggestions(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        var pending = await suggestions.ListPendingAsync(budgetProfileId, ct) ?? [];
        if (pending.Count == 0) return [];

        var rows = (await suggestions.ListTransactionsAsync(pending.SelectMany(s => s.Items.Select(i => i.TransactionId)), ct) ?? []).ToDictionary(t => t.Id);
        var accounts = (await transactions.ListPaymentMethodsAsync(budgetProfileId, ct) ?? []).ToDictionary(m => m.Id, m => string.IsNullOrEmpty(m.Alias) ? m.Name : m.Alias);

        return pending.Select(s =>
        {
            var mine = s.Items.Select(i => rows.GetValueOrDefault(i.TransactionId)).OfType<Transaction>()
                .OrderBy(t => t.Date).ToList();
            var total = s.Kind == TransferSuggestion.Pair ? mine.Select(t => Math.Abs(t.Amount)).DefaultIfEmpty(0).Max() : mine.Sum(t => Math.Abs(t.Amount));
            return new TransferSuggestionDto(s.Id, s.Kind, s.Direction, s.Description, Money.FromDecimal(total), s.CreatedAt,
                mine.Select(t => new TransferSuggestionRowDto(t.Id, t.Name ?? "", Money.FromDecimal(t.Amount), t.Date, t.PaymentMethodId,
                    t.PaymentMethodId is { } id && accounts.TryGetValue(id, out var account) ? account : "")).ToList());
        }).Where(d => d.Rows.Count > 0).ToList();
    }

    /// <param name="leaveOut">Rows of a group the answer should not touch.</param>
    public async Task ResolveTransferSuggestion(Guid userId, Guid suggestionId, string resolution, List<Guid>? leaveOut = null, CancellationToken ct = default)
    {
        var suggestion = await suggestions.GetAsync(suggestionId, ct);
        await access.EnsureCollaboratorOrAboveAsync(suggestion.BudgetProfileId, userId, ct);
        if (suggestion.Status != TransferSuggestion.Pending) throw new AppValidationException("this suggestion was already answered");

        var flow = FlowFor(suggestion, resolution);
        if (flow is not null)
        {
            var skip = (leaveOut ?? []).ToHashSet();
            foreach (var item in suggestion.Items.Where(i => !skip.Contains(i.TransactionId)))
                await transactions.SetFlowAsync(item.TransactionId, flow, ct);
        }

        await suggestions.MarkResolvedAsync(suggestion.Id, resolution, userId, ct);
        logger.LogInformation("transfer_suggestions.resolved suggestion_id={SuggestionId} profile_id={ProfileId} user_id={UserId} resolution={Resolution} rows={Rows}",
            suggestion.Id, suggestion.BudgetProfileId, userId, resolution, suggestion.Items.Count - (leaveOut?.Count ?? 0));
    }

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
