using WellSpent.Application.Budgets;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Tests.Budgets;

public class BudgetMappingTests
{
    [Fact]
    public void ToDtos_NullIsEmpty() => Assert.Empty(((IEnumerable<BudgetPeriod>?)null).ToDtos());

    [Fact]
    public void Period_ToDto_CopiesEveryField()
    {
        var p = new BudgetPeriod
        {
            Id = Guid.NewGuid(), BudgetProfileId = Guid.NewGuid(), StartDate = new DateOnly(2026, 11, 26), EndDate = new DateOnly(2026, 12, 25),
            IsArchived = true, NeedsReview = true, EndConfirmed = false,
        };
        var dto = p.ToDto();

        Assert.Equal((p.Id, p.BudgetProfileId, p.StartDate, p.EndDate, true, true, false),
            (dto.Id, dto.BudgetProfileId, dto.StartDate, dto.EndDate, dto.IsArchived, dto.NeedsReview, dto.EndConfirmed));
    }

    [Fact]
    public void Profile_ToDto_CopiesPeriodSettings()
    {
        var p = new BudgetProfile { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "Main", Cycle = "monthly", PeriodMode = "paydays", PeriodCloseDay = 31, CarryoverEnabled = true };
        var dto = p.ToDto();

        Assert.Equal(("Main", "monthly", "paydays", 31, true), (dto.Name, dto.Cycle, dto.PeriodMode, dto.PeriodCloseDay, dto.CarryoverEnabled));
    }
}
