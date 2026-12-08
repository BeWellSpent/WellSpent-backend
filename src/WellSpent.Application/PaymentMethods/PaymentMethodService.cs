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
    /// <summary>The caller must be a collaborator on the budget that person belongs to (#151).</summary>
    public async Task<PaymentMethodDto> CreatePaymentMethod(Guid userId, string name, string type, int budgetPersonId, string color, decimal? openingBalance = null, DateOnly? openingBalanceDate = null, CancellationToken ct = default)
    {
        if (budgetPersonId == 0)
        {
            throw new AppValidationException("budget_person_id is required");
        }

        BudgetPerson person;
        try
        {
            person = await profiles.GetPersonByIdAsync(budgetPersonId, ct);
        }
        catch (NotFoundException)
        {
            // Same answer as a budget the caller is not on, so person ids cannot be probed.
            logger.LogWarning("payment_method.create_denied user_id={UserId} budget_person_id={BudgetPersonId} reason=unknown_person", userId, budgetPersonId);
            throw new ForbiddenException("access denied");
        }
        await access.EnsureCollaboratorOrAboveAsync(person.BudgetProfileId, userId, ct);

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

    /// <summary>Both methods must belong to <paramref name="budgetProfileId"/>, which the caller must collaborate on (#151).</summary>
    public async Task DeletePaymentMethod(Guid userId, Guid id, Guid replacementId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);
        await EnsureInBudgetAsync(id, budgetProfileId, userId, ct);
        await EnsureInBudgetAsync(replacementId, budgetProfileId, userId, ct);
        await transactions.DeletePaymentMethodAndReassignAsync(id, replacementId, budgetProfileId, ct);
    }

    // A foreign or person-less method answers NotFound, so ids from other budgets cannot be probed.
    private async Task EnsureInBudgetAsync(Guid methodId, Guid budgetProfileId, Guid userId, CancellationToken ct)
    {
        var method = await transactions.GetPaymentMethodAsync(methodId, ct);
        var inBudget = false;
        if (method.BudgetPersonId is { } personId)
        {
            inBudget = (await profiles.GetPersonByIdAsync(personId, ct)).BudgetProfileId == budgetProfileId;
        }
        if (!inBudget)
        {
            logger.LogWarning("payment_method.not_in_budget user_id={UserId} payment_method_id={PaymentMethodId} budget_profile_id={BudgetProfileId}", userId, methodId, budgetProfileId);
            throw new NotFoundException("payment_method", methodId.ToString());
        }
    }

    public async Task<List<PaymentMethodDto>> ListPaymentMethods(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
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
