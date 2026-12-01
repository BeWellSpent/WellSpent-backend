namespace WellSpent.Domain.Entities;

public sealed class BudgetProfile
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string Name { get; set; }

    /// <summary>"weekly" | "bi_weekly" | "monthly" | "yearly".</summary>
    public string Cycle { get; set; } = "monthly";

    /// <summary>Propagated from the owner at creation; ISO 3166-1 alpha-2.</summary>
    public string? CountryCode { get; set; }

    public bool CarryoverEnabled { get; set; }
    public bool AutoUpdatePlannedAmount { get; set; } = true;

    /// <summary>"calendar" (1st to last day of the month) or "paydays" (open until a qualifying paycheck or the close-by day).</summary>
    public string PeriodMode { get; set; } = "calendar";

    /// <summary>Paydays + monthly only: the latest day of the month a new period can start (31 = last day).</summary>
    public int? PeriodCloseDay { get; set; }

    public bool IsPaydays => PeriodMode == "paydays";
    public DateTime CreatedAt { get; set; }
}
