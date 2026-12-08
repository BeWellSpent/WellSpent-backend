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
    ITransactionRepository transactions,
    ILogger<SavingsService> logger)
{
    public async Task<SavingsSourceDto> AddSavingsSource(Guid userId, Guid budgetProfileId, string name, Money amount, Guid? paymentMethodId, int[] paymentDays, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);

        var n = paymentDays.Length;
        if (n is not (1 or 2 or 4))
        {
            throw new AppValidationException("payment_days must have 1, 2, or 4 entries");
        }

        int? personId = null;
        if (paymentMethodId is { } pmId)
        {
            personId = await profiles.GetPaymentMethodBudgetPersonIdAsync(pmId, ct);
        }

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

        await SavingsTransactionSpawning.SpawnAsync(profiles, transactions, logger, budgetProfileId, source, ct);

        return SavingsSourceMapping.ToDto(source);
    }

    public async Task DeleteSavingsSource(Guid userId, int id, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);

        var source = await profiles.GetSavingsSourceAsync(id, budgetProfileId, ct);

        if (source.PaymentMethodId is not null)
        {
            await SavingsTransactionSpawning.DeleteExistingTransactionsAsync(transactions, logger, budgetProfileId, source, ct);
        }

        await profiles.DeleteSavingsSourceAsync(id, budgetProfileId, ct);
    }

    public async Task<List<SavingsSourceDto>> ListSavingsSources(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        var rows = await profiles.ListSavingsSourcesAsync(budgetProfileId, ct);
        return rows.Select(SavingsSourceMapping.ToDto).ToList();
    }

    public async Task<SavingsSourceDto> UpdateSavingsSource(Guid userId, int id, Guid budgetProfileId, string name, Money amount, Guid? paymentMethodId, int[] paymentDays, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);

        var n = paymentDays.Length;
        if (n is not (0 or 1 or 2 or 4))
        {
            throw new AppValidationException("payment_days must have 1, 2, or 4 entries");
        }

        var old = await profiles.GetSavingsSourceAsync(id, budgetProfileId, ct);

        int? personId = null;
        if (paymentMethodId is { } pmId)
        {
            personId = await profiles.GetPaymentMethodBudgetPersonIdAsync(pmId, ct);
        }

        var freq = n == 0 ? "" : PaymentDaysFrequency(n);

        var updated = await profiles.UpdateSavingsSourceAsync(new SavingsSource
        {
            Id = id,
            BudgetProfileId = budgetProfileId,
            Name = name,
            Amount = amount.ToDecimal(),
            Frequency = freq,
            BudgetPersonId = personId,
            PaymentMethodId = paymentMethodId,
            PaymentDays = paymentDays,
        }, ct);

        if (old.PaymentMethodId is not null)
        {
            await SavingsTransactionSpawning.DeleteExistingTransactionsAsync(transactions, logger, budgetProfileId, old, ct);
        }
        if (updated.PaymentMethodId is not null && updated.PaymentDays.Length > 0)
        {
            await SavingsTransactionSpawning.SpawnAsync(profiles, transactions, logger, budgetProfileId, updated, ct);
        }

        return SavingsSourceMapping.ToDto(updated);
    }

    

    internal static string PaymentDaysFrequency(int n) => n switch
    {
        2 => "bi_weekly",
        4 => "weekly",
        _ => "monthly",
    };
}

/// <summary>Mirrors Go's AddSavingsSource, including the Fixed/Savings transaction it spawns in the current period via createSavingsTransactions.</summary>

/// <summary>Mirrors Go's UpdateSavingsSource, including its quirk: empty PaymentDays writes an empty-string frequency, not "preserve existing" as Go's own comment claims.</summary>
