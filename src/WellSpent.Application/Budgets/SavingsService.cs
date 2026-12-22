using Microsoft.Extensions.Logging;
using WellSpent.Application.Budgets;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Budgets;

public sealed class SavingsService(
    BudgetAccessGuard access,
    IBudgetProfileRepository profiles,
    ILogger<SavingsService> logger)
{
    public async Task<SavingsSourceDto> AddSavingsSource(Guid userId, Guid budgetProfileId, string name, Money amount, int? budgetPersonId, Guid? paymentMethodId, int[] paymentDays, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);

        var n = paymentDays.Length;
        if (n is not (0 or 1 or 2 or 4))
        {
            throw new AppValidationException("payment_days must have 0, 1, 2, or 4 entries");
        }

        var personId = await ResolvePersonIdAsync(budgetProfileId, budgetPersonId, paymentMethodId, ct);

        var source = await profiles.AddSavingsSourceAsync(new SavingsSource
        {
            BudgetProfileId = budgetProfileId,
            BudgetPersonId = personId,
            Name = name,
            Amount = amount.ToDecimal(),
            Frequency = PaymentDaysFrequency(n),
            PaymentMethodId = paymentMethodId,
            PaymentDays = paymentDays,
        }, ct);

        logger.LogInformation("savings.source_added savings_source_id={SavingsSourceId} profile_id={ProfileId} person_id={PersonId}", source.Id, budgetProfileId, personId);
        return SavingsSourceMapping.ToDto(source);
    }

    public async Task DeleteSavingsSource(Guid userId, int id, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);

        await profiles.GetSavingsSourceAsync(id, budgetProfileId, ct);
        await profiles.DeleteSavingsSourceAsync(id, budgetProfileId, ct);
        logger.LogInformation("savings.source_deleted savings_source_id={SavingsSourceId} profile_id={ProfileId}", id, budgetProfileId);
    }

    public async Task<List<SavingsSourceDto>> ListSavingsSources(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        var rows = await profiles.ListSavingsSourcesAsync(budgetProfileId, ct);
        return rows.Select(SavingsSourceMapping.ToDto).ToList();
    }

    public async Task<SavingsSourceDto> UpdateSavingsSource(Guid userId, int id, Guid budgetProfileId, string name, Money amount, int? budgetPersonId, Guid? paymentMethodId, int[] paymentDays, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);

        var n = paymentDays.Length;
        if (n is not (0 or 1 or 2 or 4))
        {
            throw new AppValidationException("payment_days must have 0, 1, 2, or 4 entries");
        }

        await profiles.GetSavingsSourceAsync(id, budgetProfileId, ct);
        var personId = await ResolvePersonIdAsync(budgetProfileId, budgetPersonId, paymentMethodId, ct);

        var updated = await profiles.UpdateSavingsSourceAsync(new SavingsSource
        {
            Id = id,
            BudgetProfileId = budgetProfileId,
            Name = name,
            Amount = amount.ToDecimal(),
            Frequency = PaymentDaysFrequency(n),
            BudgetPersonId = personId,
            PaymentMethodId = paymentMethodId,
            PaymentDays = paymentDays,
        }, ct);

        logger.LogInformation("savings.source_updated savings_source_id={SavingsSourceId} profile_id={ProfileId} person_id={PersonId}", id, budgetProfileId, personId);
        return SavingsSourceMapping.ToDto(updated);
    }

    /// <summary>The saver: the named person (which must belong to this budget), else the person behind the legacy payment method, else nobody.</summary>
    private async Task<int?> ResolvePersonIdAsync(Guid budgetProfileId, int? budgetPersonId, Guid? paymentMethodId, CancellationToken ct)
    {
        if (budgetPersonId is { } personId and > 0)
        {
            return (await profiles.GetPersonAsync(personId, budgetProfileId, ct)).Id;
        }
        var viaMethod = paymentMethodId is { } pmId ? await profiles.GetPaymentMethodBudgetPersonIdAsync(pmId, ct) : null;
        // The legacy method must lead to a person on this budget, not to someone else's (#161).
        if (viaMethod is { } methodPersonId)
        {
            await profiles.GetPersonAsync(methodPersonId, budgetProfileId, ct);
        }
        return viaMethod;
    }

    internal static string PaymentDaysFrequency(int n) => n switch
    {
        2 => "bi_weekly",
        4 => "weekly",
        _ => "monthly",
    };
}


