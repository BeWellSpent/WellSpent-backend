using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Application.Reports;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.PaymentMethods;

public sealed class PaymentMethodService(
    ITransactionRepository transactions,
    BudgetAccessGuard access,
    IBudgetProfileRepository profiles,
    ILogger<PaymentMethodService> logger)
{
    /// <summary>
    /// Mirrors a real gap in Go, carried over rather than silently closed: the
    /// only check is that BudgetPersonId is non-zero — there is no verification
    /// that the caller is actually a member of that person's budget. Noted here
    /// so it isn't mistaken for an oversight in this port specifically.
    /// </summary>
    public async Task<PaymentMethodDto> CreatePaymentMethod(Guid userId, string name, string type, int budgetPersonId, string color, decimal? openingBalance = null, DateOnly? openingBalanceDate = null, CancellationToken ct = default)
    {
        if (budgetPersonId == 0)
        {
            throw new AppValidationException("budget_person_id is required");
        }

        var typeId = PaymentTypeMapping.ToId(type);
        var method = await transactions.CreatePaymentMethodAsync(new PaymentMethod
        {
            Name = name,
            PaymentTypeId = typeId,
            UserId = userId,
            BudgetPersonId = budgetPersonId,
            Color = color,
        }, ct);

        // Only a credit card has a balance; anything else ignores the field rather than failing the create.
        if (openingBalance is { } opening && AccountBalances.HoldsBalance(typeId))
        {
            await transactions.SetPaymentMethodBalanceAsync(method.Id, opening, OpeningBalances.AsOf(openingBalanceDate), "manual", ct);
            method = await transactions.GetPaymentMethodAsync(method.Id, ct);
        }

        return PaymentMethodMapping.ToDto(method);
    }

    /// <summary>
    /// Mirrors a real gap in Go, carried over rather than silently closed: the
    /// final deactivation (`is_active = FALSE`) is not itself scoped by
    /// BudgetProfileId, only the reassignment CTEs are — so this only checks
    /// that the caller is a collaborator on BudgetProfileId and that both ids
    /// exist, not that they actually belong to that profile.
    /// </summary>
    public async Task DeletePaymentMethod(Guid userId, Guid id, Guid replacementId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);
        await transactions.GetPaymentMethodAsync(id, ct);
        await transactions.GetPaymentMethodAsync(replacementId, ct);
        await transactions.DeletePaymentMethodAndReassignAsync(id, replacementId, budgetProfileId, ct);
    }

    /// <summary>No membership check — mirrors Go, which only requires an authenticated caller, not a member of this specific budget.</summary>
    public async Task<List<PaymentMethodDto>> ListPaymentMethods(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        var rows = await transactions.ListPaymentMethodsAsync(budgetProfileId, ct);
        return rows.Select(PaymentMethodMapping.ToDto).ToList();
    }

    /// <summary>What was owed on a manual credit card on a date. A bank-linked card takes its balance from the bank instead.</summary>
    public async Task<PaymentMethodDto> SetPaymentMethodOpeningBalance(Guid userId, Guid id, decimal openingBalance, DateOnly openingBalanceDate, CancellationToken ct)
    {
        var method = await transactions.GetPaymentMethodAsync(id, ct);
        if (method.BudgetPersonId is { } personId)
        {
            var person = await profiles.GetPersonByIdAsync(personId, ct);
            await access.EnsureCollaboratorOrAboveAsync(person.BudgetProfileId, userId, ct);
        }
        else if (method.UserId != userId)
        {
            throw new ForbiddenException("access denied");
        }

        if (!AccountBalances.HoldsBalance(method.PaymentTypeId) || method.PlaidAccountId is not null)
        {
            throw new AppValidationException("only a credit card, checking or savings account that is not linked to a bank has an opening balance");
        }
        if (openingBalance < 0)
        {
            throw new AppValidationException("opening balance cannot be negative");
        }

        await transactions.SetPaymentMethodBalanceAsync(id, openingBalance, OpeningBalances.AsOf(openingBalanceDate), "manual", ct);
        logger.LogInformation("payment_method.opening_balance_set payment_method_id={PaymentMethodId} user_id={UserId} as_of={AsOf}",
            id, userId, openingBalanceDate);
        return PaymentMethodMapping.ToDto(await transactions.GetPaymentMethodAsync(id, ct));
    }

    /// <summary>Name/color/alias only — PaymentType can't change after creation. Empty alias clears it.</summary>
    public async Task<PaymentMethodDto> UpdatePaymentMethod(Guid userId, Guid id, string name, string color, string rawAlias, CancellationToken ct)
    {
        var method = await transactions.GetPaymentMethodAsync(id, ct);
        if (method.BudgetPersonId is { } personId)
        {
            var person = await profiles.GetPersonByIdAsync(personId, ct);
            await access.EnsureCollaboratorOrAboveAsync(person.BudgetProfileId, userId, ct);
        }
        else if (method.UserId != userId)
        {
            throw new ForbiddenException("access denied");
        }

        var alias = rawAlias == "" ? null : rawAlias;
        var updated = await transactions.UpdatePaymentMethodAsync(id, name, color, alias, ct);
        return PaymentMethodMapping.ToDto(updated);
    }
}
