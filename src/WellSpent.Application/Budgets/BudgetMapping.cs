using WellSpent.Domain.Entities;

namespace WellSpent.Application.Budgets;

/// <summary>Entity to wire shape for the budget aggregate. The DTOs are positional records, so adding a field to one fails to compile here until it is mapped.</summary>
public static class BudgetMapping
{
    public static BudgetProfileDto ToDto(this BudgetProfile p) =>
        new(p.Id, p.UserId, p.Name, p.Cycle, p.CountryCode, p.CarryoverEnabled, p.AutoUpdatePlannedAmount, p.PeriodMode, p.PeriodCloseDay);

    public static BudgetPeriodDto ToDto(this BudgetPeriod p) =>
        new(p.Id, p.BudgetProfileId, p.StartDate, p.EndDate, p.IsArchived, p.NeedsReview, p.EndConfirmed);

    public static BudgetPersonDto ToDto(this BudgetPerson p) =>
        new(p.Id, p.BudgetProfileId, p.UserName, p.UserId, p.Color, p.Role, p.PlanChartType, p.OverviewChartType, p.ManualMatchReviewEnabled, p.FocusedViewEnabled);

    public static List<BudgetProfileDto> ToDtos(this IEnumerable<BudgetProfile>? rows) => (rows ?? []).Select(ToDto).ToList();

    public static List<BudgetPeriodDto> ToDtos(this IEnumerable<BudgetPeriod>? rows) => (rows ?? []).Select(ToDto).ToList();

    public static List<BudgetPersonDto> ToDtos(this IEnumerable<BudgetPerson>? rows) => (rows ?? []).Select(ToDto).ToList();
}
