using MediatR;
using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Application.Reports;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.PaymentMethods.SetPaymentMethodOpeningBalance;

/// <summary>What was owed on a manual credit card on a date. A bank-linked card takes its balance from the bank instead.</summary>
public sealed record SetPaymentMethodOpeningBalanceCommand(Guid UserId, Guid Id, decimal OpeningBalance, DateOnly OpeningBalanceDate)
    : IRequest<PaymentMethodDto>;

public sealed class SetPaymentMethodOpeningBalanceCommandHandler(
    ITransactionRepository transactions, IBudgetProfileRepository profiles, BudgetAccessGuard access,
    ILogger<SetPaymentMethodOpeningBalanceCommandHandler> logger)
    : IRequestHandler<SetPaymentMethodOpeningBalanceCommand, PaymentMethodDto>
{
    public async Task<PaymentMethodDto> Handle(SetPaymentMethodOpeningBalanceCommand request, CancellationToken ct)
    {
        var method = await transactions.GetPaymentMethodAsync(request.Id, ct);
        if (method.BudgetPersonId is { } personId)
        {
            var person = await profiles.GetPersonByIdAsync(personId, ct);
            await access.EnsureCollaboratorOrAboveAsync(person.BudgetProfileId, request.UserId, ct);
        }
        else if (method.UserId != request.UserId)
        {
            throw new ForbiddenException("access denied");
        }

        if (!AccountBalances.HoldsBalance(method.PaymentTypeId) || method.PlaidAccountId is not null)
        {
            throw new AppValidationException("only a credit card, checking or savings account that is not linked to a bank has an opening balance");
        }
        if (request.OpeningBalance < 0)
        {
            throw new AppValidationException("opening balance cannot be negative");
        }

        await transactions.SetPaymentMethodBalanceAsync(request.Id, request.OpeningBalance, OpeningBalances.AsOf(request.OpeningBalanceDate), "manual", ct);
        logger.LogInformation("payment_method.opening_balance_set payment_method_id={PaymentMethodId} user_id={UserId} as_of={AsOf}",
            request.Id, request.UserId, request.OpeningBalanceDate);
        return PaymentMethodMapping.ToDto(await transactions.GetPaymentMethodAsync(request.Id, ct));
    }
}
