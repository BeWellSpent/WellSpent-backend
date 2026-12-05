using MediatR;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;

namespace WellSpent.Application.TransferSuggestions.ListTransferSuggestions;

public sealed record ListTransferSuggestionsQuery(Guid UserId, Guid BudgetProfileId) : IRequest<List<TransferSuggestionDto>>;

public sealed class ListTransferSuggestionsQueryHandler(
    BudgetAccessGuard access, ITransferSuggestionRepository suggestions, ITransactionRepository transactions)
    : IRequestHandler<ListTransferSuggestionsQuery, List<TransferSuggestionDto>>
{
    public async Task<List<TransferSuggestionDto>> Handle(ListTransferSuggestionsQuery request, CancellationToken ct)
    {
        await access.EnsureMemberAsync(request.BudgetProfileId, request.UserId, ct);
        var pending = await suggestions.ListPendingAsync(request.BudgetProfileId, ct) ?? [];
        if (pending.Count == 0) return [];

        var rows = (await suggestions.ListTransactionsAsync(pending.SelectMany(s => s.Items.Select(i => i.TransactionId)), ct) ?? []).ToDictionary(t => t.Id);
        var accounts = (await transactions.ListPaymentMethodsAsync(request.BudgetProfileId, ct) ?? []).ToDictionary(m => m.Id, m => string.IsNullOrEmpty(m.Alias) ? m.Name : m.Alias);

        return pending.Select(s =>
        {
            var mine = s.Items.Select(i => rows.GetValueOrDefault(i.TransactionId)).OfType<Domain.Entities.Transaction>()
                .OrderBy(t => t.Date).ToList();
            var total = s.Kind == Domain.Entities.TransferSuggestion.Pair ? mine.Select(t => Math.Abs(t.Amount)).DefaultIfEmpty(0).Max() : mine.Sum(t => Math.Abs(t.Amount));
            return new TransferSuggestionDto(s.Id, s.Kind, s.Direction, s.Description, Money.FromDecimal(total), s.CreatedAt,
                mine.Select(t => new TransferSuggestionRowDto(t.Id, t.Name ?? "", Money.FromDecimal(t.Amount), t.Date, t.PaymentMethodId,
                    t.PaymentMethodId is { } id && accounts.TryGetValue(id, out var account) ? account : "")).ToList());
        }).Where(d => d.Rows.Count > 0).ToList();
    }
}
