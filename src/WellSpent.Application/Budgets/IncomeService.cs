using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Budgets;

public sealed class IncomeService(
    BudgetAccessGuard access,
    IBudgetProfileRepository profiles,
    IUserRepository users,
    TaxReserveRecalculator taxReserve)
{
    public async Task<IncomeSourceDto> AddIncomeSource(Guid userId, Guid budgetProfileId, string name, string incomeType, Money defaultAmount, bool recurring, int? budgetPersonId, string paymentFrequency, bool beforeTax, DateOnly? anchorDate = null, int earlyArrivalToleranceDays = 0, bool adjustForWeekends = true, bool startsPeriod = false, CancellationToken ct = default)
    {
        var profile = await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);
        await access.EnsurePersonInBudgetAsync(budgetPersonId, budgetProfileId, ct);

        // Free tier: max 2 income sources per person.
        var owner = await users.GetByIdAsync(profile.UserId, ct);
        if (owner.Plan == "free")
        {
            var existing = await profiles.ListIncomeSourcesAsync(budgetProfileId, ct) ?? [];
            var count = existing.Count(src => src.EffectiveTo is null && src.BudgetPersonId == budgetPersonId);
            if (count >= 2)
            {
                throw new AppValidationException("free tier: income sources are limited to 2 per person; upgrade to Pro for unlimited");
            }
        }

        var source = await profiles.AddIncomeSourceAsync(new IncomeSource
        {
            BudgetProfileId = budgetProfileId,
            BudgetPersonId = budgetPersonId,
            Name = name,
            IncomeType = incomeType,
            DefaultAmount = defaultAmount.ToDecimal(),
            Recurring = recurring,
            PaymentFrequency = paymentFrequency,
            BeforeTax = beforeTax,
            AnchorDate = anchorDate,
            EarlyArrivalToleranceDays = earlyArrivalToleranceDays,
            AdjustForWeekends = adjustForWeekends,
            StartsPeriod = startsPeriod,
        }, ct);

        await ClearOtherStarters(profiles, budgetProfileId, source, ct);

        await taxReserve.RecalculateAsync(budgetProfileId, ct);

        return IncomeSourceMapping.ToDto(source);
    }

    public async Task DeleteIncomeSource(Guid userId, int id, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);
        await profiles.DeleteIncomeSourceAsync(id, budgetProfileId, ct);
        await taxReserve.RecalculateAsync(budgetProfileId, ct);
    }

    public async Task<List<IncomeEntryDto>> ListIncomeEntries(Guid userId, Guid budgetPeriodId, CancellationToken ct)
    {
        var period = await profiles.GetPeriodByIdAsync(budgetPeriodId, ct);
        await access.EnsureMemberAsync(period.BudgetProfileId, userId, ct);
        var rows = await profiles.ListIncomeEntriesAsync(budgetPeriodId, ct);
        return rows.Select(IncomeEntryMapping.ToDto).ToList();
    }

    public async Task<List<IncomeSourceDto>> ListIncomeSources(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        var rows = await profiles.ListIncomeSourcesAsync(budgetProfileId, ct) ?? [];
        return rows.Where(s => s.EffectiveTo is null).Select(IncomeSourceMapping.ToDto).ToList();
    }

    /// <summary>Only the amount is editable per period; source metadata is the source of truth.</summary>
    public async Task<IncomeEntryDto> UpdateIncomeEntry(Guid userId, int id, Guid budgetPeriodId, Money amount, CancellationToken ct)
    {
        // Mirrors Go's assertPeriodCollaborator: archived check comes before
        // the role check, so a non-collaborator on an archived period sees
        // the archived error, not a forbidden one.
        var period = await profiles.GetPeriodByIdAsync(budgetPeriodId, ct);
        await access.EnsureCollaboratorOrAboveAsync(period.BudgetProfileId, userId, ct);

        var entry = await profiles.UpdateIncomeEntryAsync(id, budgetPeriodId, amount.ToDecimal(), ct);
        return IncomeEntryMapping.ToDto(entry);
    }

    public async Task<IncomeSourceDto> UpdateIncomeSource(Guid userId, int id, Guid budgetProfileId, string name, string incomeType, Money defaultAmount, bool recurring, int? budgetPersonId, string paymentFrequency, bool beforeTax, DateOnly? anchorDate = null, int earlyArrivalToleranceDays = 0, bool adjustForWeekends = true, bool startsPeriod = false, CancellationToken ct = default)
    {
        var profile = await access.EnsureCollaboratorOrAboveAsync(budgetProfileId, userId, ct);
        await access.EnsurePersonInBudgetAsync(budgetPersonId, budgetProfileId, ct);

        var allSources = await profiles.ListIncomeSourcesAsync(budgetProfileId, ct) ?? [];
        var existing = allSources.FirstOrDefault(s => s.Id == id)
            ?? throw new NotFoundException("income_source", id.ToString());

        var scheduleChanged = existing.AnchorDate != anchorDate
            || existing.EarlyArrivalToleranceDays != earlyArrivalToleranceDays
            || existing.AdjustForWeekends != adjustForWeekends;

        BudgetPeriod? currentPeriod = null;
        if (scheduleChanged)
        {
            try
            {
                currentPeriod = await profiles.GetLatestPeriodAsync(budgetProfileId, ct);
            }
            catch (NotFoundException)
            {
                // No period yet to fork against — update in place below instead.
            }
        }

        IncomeSource source;
        if (currentPeriod is null)
        {
            source = await UpdateInPlaceAsync(id, budgetProfileId, name, incomeType, defaultAmount, recurring, budgetPersonId, paymentFrequency, beforeTax, anchorDate, earlyArrivalToleranceDays, adjustForWeekends, startsPeriod, ct);
        }
        else
        {
            var predictedNextStart = IncomePeriodDates.ComputeNext(allSources, profile.Cycle, currentPeriod.EndDate).Start;
            await profiles.SetIncomeSourceEffectiveToAsync(existing.Id, predictedNextStart, ct);

            source = await profiles.AddIncomeSourceAsync(new IncomeSource
            {
                BudgetProfileId = budgetProfileId,
                Name = name,
                IncomeType = incomeType,
                DefaultAmount = defaultAmount.ToDecimal(),
                Recurring = recurring,
                BudgetPersonId = budgetPersonId,
                PaymentFrequency = paymentFrequency,
                BeforeTax = beforeTax,
                AnchorDate = anchorDate,
                EarlyArrivalToleranceDays = earlyArrivalToleranceDays,
                AdjustForWeekends = adjustForWeekends,
                StartsPeriod = startsPeriod,
                EffectiveFrom = predictedNextStart,
                EffectiveTo = null,
            }, ct);
        }

        await ClearOtherStarters(profiles, budgetProfileId, source, ct);
        await taxReserve.RecalculateAsync(budgetProfileId, ct);

        return IncomeSourceMapping.ToDto(source);
    }


    /// <summary>At most one pay day per person starts the budget: the newest flag wins.</summary>
    internal static async Task ClearOtherStarters(IBudgetProfileRepository profiles, Guid profileId, IncomeSource source, CancellationToken ct)
    {
        if (source.StartsPeriod && source.BudgetPersonId is { } personId)
            await profiles.ClearStartsPeriodAsync(profileId, personId, source.Id, ct);
    }


    private async Task<IncomeSource> UpdateInPlaceAsync(
        int id, Guid budgetProfileId, string name, string incomeType, Money defaultAmount, bool recurring, int? budgetPersonId,
        string paymentFrequency, bool beforeTax, DateOnly? anchorDate, int earlyArrivalToleranceDays, bool adjustForWeekends, bool startsPeriod,
        CancellationToken ct) =>
        await profiles.UpdateIncomeSourceAsync(new IncomeSource
        {
            Id = id,
            BudgetProfileId = budgetProfileId,
            Name = name,
            IncomeType = incomeType,
            DefaultAmount = defaultAmount.ToDecimal(),
            Recurring = recurring,
            BudgetPersonId = budgetPersonId,
            PaymentFrequency = paymentFrequency,
            BeforeTax = beforeTax,
            AnchorDate = anchorDate,
            EarlyArrivalToleranceDays = earlyArrivalToleranceDays,
            AdjustForWeekends = adjustForWeekends,
            StartsPeriod = startsPeriod,
        }, ct);
}

/// <summary>
/// Full-replace update. Renaming/retuning the amount etc. mutates the row in
/// place, but changing the pay schedule (AnchorDate/EarlyArrivalToleranceDays)
/// forks a new row instead — the old one is capped at the next predicted
/// period boundary so past periods keep reading the schedule that was
/// actually in force, rather than retroactively rewriting history.
/// </summary>
