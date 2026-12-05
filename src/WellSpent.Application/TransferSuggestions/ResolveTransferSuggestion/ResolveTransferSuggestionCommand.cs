using MediatR;
using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.TransferSuggestions.ResolveTransferSuggestion;

/// <param name="LeaveOut">Rows of a group the answer should not touch.</param>
public sealed record ResolveTransferSuggestionCommand(Guid UserId, Guid SuggestionId, string Resolution, List<Guid>? LeaveOut = null) : IRequest<Unit>;

public sealed class ResolveTransferSuggestionCommandHandler(
    BudgetAccessGuard access, ITransferSuggestionRepository suggestions, ITransactionRepository transactions,
    ILogger<ResolveTransferSuggestionCommandHandler> logger)
    : IRequestHandler<ResolveTransferSuggestionCommand, Unit>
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

    public async Task<Unit> Handle(ResolveTransferSuggestionCommand request, CancellationToken ct)
    {
        var suggestion = await suggestions.GetAsync(request.SuggestionId, ct);
        await access.EnsureCollaboratorOrAboveAsync(suggestion.BudgetProfileId, request.UserId, ct);
        if (suggestion.Status != TransferSuggestion.Pending) throw new AppValidationException("this suggestion was already answered");

        var flow = FlowFor(suggestion, request.Resolution);
        if (flow is not null)
        {
            var skip = (request.LeaveOut ?? []).ToHashSet();
            foreach (var item in suggestion.Items.Where(i => !skip.Contains(i.TransactionId)))
                await transactions.SetFlowAsync(item.TransactionId, flow, ct);
        }

        await suggestions.MarkResolvedAsync(suggestion.Id, request.Resolution, request.UserId, ct);
        logger.LogInformation("transfer_suggestions.resolved suggestion_id={SuggestionId} profile_id={ProfileId} user_id={UserId} resolution={Resolution} rows={Rows}",
            suggestion.Id, suggestion.BudgetProfileId, request.UserId, request.Resolution, suggestion.Items.Count - (request.LeaveOut?.Count ?? 0));
        return Unit.Value;
    }
}
