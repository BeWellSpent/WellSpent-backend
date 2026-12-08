using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Application.Notifications;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Budgets;

public sealed class BudgetPeriodService(
    BudgetAccessGuard access,
    IBudgetProfileRepository profiles,
    ITransactionRepository transactions,
    IFixedExpenseRepository fixedExpenses,
    TaxReserveRecalculator taxReserve,
    PeriodPlanSnapshotter snapshotter,
    NotificationDispatcher notifications,
    ILogger<BudgetPeriodService> logger)
{
    /// <summary>Admin-only.</summary>
    public async Task<BudgetPeriodDto> CreateBudgetPeriod(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        var profile = await access.EnsureAdminAsync(budgetProfileId, userId, ct);
        var period = await BudgetPeriodRollover.CreateNextPeriodAsync(profiles, transactions, fixedExpenses, taxReserve, snapshotter, logger, profile, ct);
        await notifications.HandlePeriodCreatedAsync(period, ct);
        return period.ToDto();
    }

    public async Task<BudgetPeriodDto> GetBudgetPeriod(Guid userId, Guid id, CancellationToken ct)
    {
        var period = await profiles.GetPeriodByIdAsync(id, ct);
        await access.EnsureMemberAsync(period.BudgetProfileId, userId, ct);
        return period.ToDto();
    }

    public async Task<List<BudgetPeriodDto>> ListBudgetPeriods(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        var rows = await profiles.ListPeriodsAsync(budgetProfileId, ct);
        return rows.ToDtos();
    }

    /// <summary>Admin-only. Picks how periods are cut; the open period keeps its dates and only gains or loses its provisional end.</summary>
    public async Task<BudgetProfileDto> SetBudgetPeriodSettings(Guid userId, Guid budgetProfileId, string periodMode, int? periodCloseDay, CancellationToken ct)
    {
        var profile = await access.EnsureAdminAsync(budgetProfileId, userId, ct);

        if (periodMode is not ("calendar" or "paydays"))
            throw new AppValidationException("period_mode must be calendar or paydays");
        if (periodCloseDay is { } day && (day is < 1 or > 31))
            throw new AppValidationException("period_close_day must be between 1 and 31");
        if (periodCloseDay is not null && (periodMode != "paydays" || profile.Cycle != "monthly"))
            throw new AppValidationException("period_close_day only applies to monthly paydays budgets");

        int? closeDay = null;
        if (periodMode == "paydays" && profile.Cycle == "monthly")
        {
            var sources = await profiles.ListIncomeSourcesAsync(budgetProfileId, ct) ?? [];
            closeDay = periodCloseDay ?? profile.PeriodCloseDay ?? DefaultCloseDay(sources);
        }

        var updated = await profiles.SetPeriodSettingsAsync(budgetProfileId, periodMode, closeDay, ct);

        try
        {
            var latest = await profiles.GetLatestPeriodAsync(budgetProfileId, ct);
            await profiles.UpdatePeriodDatesAsync(latest.Id, latest.StartDate, latest.EndDate, periodMode == "calendar", ct);
        }
        catch (NotFoundException)
        {
            // No period yet: the first one is created with the right flag.
        }

        logger.LogInformation("budget.period_settings_changed profile_id={ProfileId} user_id={UserId} mode={Mode} close_day={CloseDay}",
            budgetProfileId, userId, periodMode, closeDay);
        return updated.ToDto();
    }

    

    /// <summary>The day after the starting payday's day of month (31 wraps to the 1st), so the default never cuts before the real payday.</summary>
    internal static int DefaultCloseDay(IReadOnlyList<WellSpent.Domain.Entities.IncomeSource> sources)
    {
        var current = sources.Where(s => IncomePeriodDates.IsRegular(s) && s.EffectiveTo is null && s.PaymentFrequency == "monthly").ToList();
        var pool = IncomePeriodDates.StartingPool(current);
        if (pool.Count == 0) return 1;
        var payday = pool.Max(s => s.AnchorDate!.Value.Day);
        return payday >= 31 ? 1 : payday + 1;
    }
}
