using AutoMapper;
using MediatR;
using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Budgets.SetBudgetPeriodSettings;

/// <summary>Admin-only. Picks how periods are cut; the open period keeps its dates and only gains or loses its provisional end.</summary>
public sealed record SetBudgetPeriodSettingsCommand(Guid UserId, Guid BudgetProfileId, string PeriodMode, int? PeriodCloseDay)
    : IRequest<BudgetProfileDto>;

public sealed class SetBudgetPeriodSettingsCommandHandler(
    BudgetAccessGuard access, IBudgetProfileRepository profiles, IMapper mapper, ILogger<SetBudgetPeriodSettingsCommandHandler> logger)
    : IRequestHandler<SetBudgetPeriodSettingsCommand, BudgetProfileDto>
{
    public async Task<BudgetProfileDto> Handle(SetBudgetPeriodSettingsCommand request, CancellationToken ct)
    {
        var profile = await access.EnsureAdminAsync(request.BudgetProfileId, request.UserId, ct);

        if (request.PeriodMode is not ("calendar" or "paydays"))
            throw new AppValidationException("period_mode must be calendar or paydays");
        if (request.PeriodCloseDay is { } day && (day is < 1 or > 31))
            throw new AppValidationException("period_close_day must be between 1 and 31");
        if (request.PeriodCloseDay is not null && (request.PeriodMode != "paydays" || profile.Cycle != "monthly"))
            throw new AppValidationException("period_close_day only applies to monthly paydays budgets");

        int? closeDay = null;
        if (request.PeriodMode == "paydays" && profile.Cycle == "monthly")
        {
            var sources = await profiles.ListIncomeSourcesAsync(request.BudgetProfileId, ct) ?? [];
            closeDay = request.PeriodCloseDay ?? profile.PeriodCloseDay ?? DefaultCloseDay(sources);
        }

        var updated = await profiles.SetPeriodSettingsAsync(request.BudgetProfileId, request.PeriodMode, closeDay, ct);

        try
        {
            var latest = await profiles.GetLatestPeriodAsync(request.BudgetProfileId, ct);
            await profiles.UpdatePeriodDatesAsync(latest.Id, latest.StartDate, latest.EndDate, request.PeriodMode == "calendar", ct);
        }
        catch (NotFoundException)
        {
            // No period yet: the first one is created with the right flag.
        }

        logger.LogInformation("budget.period_settings_changed profile_id={ProfileId} user_id={UserId} mode={Mode} close_day={CloseDay}",
            request.BudgetProfileId, request.UserId, request.PeriodMode, closeDay);
        return mapper.Map<BudgetProfileDto>(updated);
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
