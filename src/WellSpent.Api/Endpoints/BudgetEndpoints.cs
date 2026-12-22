using WellSpent.Application.Reports;
using WellSpent.Application.FixedExpenses;
using WellSpent.Api.Auth;
using WellSpent.Application.Budgets;
using WellSpent.Application.Common;
using WellSpent.Application.ExpenseAllocations;
using WellSpent.Application.ExpenseSummary;
using WellSpent.Application.PaymentMethods;
using WellSpent.Application.TransactionReviews;
using WellSpent.Api.Json;

namespace WellSpent.Api.Endpoints;

public static class BudgetEndpoints
{
    public static void MapBudgetEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/budgets").WithTags("budgets").RequireAuthorization();

        // ── Profile CRUD ─────────────────────────────────────────────────
        group.MapPost("", async (CreateBudgetProfileRequestBody body, HttpContext ctx, BudgetProfileService budgetProfileService, CancellationToken ct) =>
        {
            var result = await budgetProfileService.CreateBudgetProfile(CurrentUser.GetId(ctx), body.Name, body.Cycle, ct);
            return Results.Ok(new ProfilePeriodResponse(result.Profile, result.Period));
        });

        group.MapGet("", async (HttpContext ctx, BudgetProfileService budgetProfileService, CancellationToken ct) =>
        {
            var profiles = await budgetProfileService.ListBudgetProfiles(CurrentUser.GetId(ctx), ct);
            return Results.Ok(new ProfilesResponse(profiles));
        });

        group.MapGet("/{id:guid}", async (Guid id, HttpContext ctx, BudgetProfileService budgetProfileService, CancellationToken ct) =>
        {
            var profile = await budgetProfileService.GetBudgetProfile(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new ProfileResponse(profile));
        });

        group.MapPut("/{id:guid}", async (Guid id, UpdateBudgetProfileRequestBody body, HttpContext ctx, BudgetProfileService budgetProfileService, CancellationToken ct) =>
        {
            var profile = await budgetProfileService.UpdateBudgetProfile(CurrentUser.GetId(ctx), id, body.Name, body.Cycle, ct);
            return Results.Ok(new ProfileResponse(profile));
        });

        group.MapPut("/{id:guid}/auto-update-planned-amount", async (Guid id, EnabledRequestBody body, HttpContext ctx, BudgetProfileService budgetProfileService, CancellationToken ct) =>
        {
            var profile = await budgetProfileService.SetBudgetAutoUpdatePlannedAmount(CurrentUser.GetId(ctx), id, body.Enabled, ct);
            return Results.Ok(new ProfileResponse(profile));
        });

        group.MapPut("/{id:guid}/period-settings", async (Guid id, PeriodSettingsRequestBody body, HttpContext ctx, BudgetPeriodService budgetPeriodService, CancellationToken ct) =>
        {
            var profile = await budgetPeriodService.SetBudgetPeriodSettings(CurrentUser.GetId(ctx), id, body.PeriodMode, body.PeriodCloseDay, ct);
            return Results.Ok(new ProfileResponse(profile));
        });

        group.MapDelete("/{id:guid}", async (Guid id, HttpContext ctx, BudgetProfileService budgetProfileService, CancellationToken ct) =>
        {
            await budgetProfileService.DeleteBudgetProfile(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok();
        });

        // ── Period ───────────────────────────────────────────────────────
        group.MapPost("/{id:guid}/periods", async (Guid id, HttpContext ctx, BudgetPeriodService budgetPeriodService, CancellationToken ct) =>
        {
            var period = await budgetPeriodService.CreateBudgetPeriod(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new PeriodResponse(period));
        });

        group.MapGet("/{id:guid}/periods", async (Guid id, HttpContext ctx, BudgetPeriodService budgetPeriodService, CancellationToken ct) =>
        {
            var periods = await budgetPeriodService.ListBudgetPeriods(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new PeriodsResponse(periods));
        });

        // ── People ───────────────────────────────────────────────────────
        group.MapPost("/{id:guid}/people", async (Guid id, AddBudgetPeopleRequestBody body, HttpContext ctx, BudgetPeopleService budgetPeopleService, CancellationToken ct) =>
        {
            var people = body.People.Select(p => new NewBudgetPersonInput(p.UserName, p.UserId, p.Color ?? "")).ToList();
            var result = await budgetPeopleService.AddBudgetPeople(CurrentUser.GetId(ctx), id, people, ct);
            return Results.Ok(new PeopleResponse(result));
        });

        group.MapGet("/{id:guid}/people", async (Guid id, HttpContext ctx, BudgetPeopleService budgetPeopleService, CancellationToken ct) =>
        {
            var people = await budgetPeopleService.ListBudgetPeople(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new PeopleResponse(people));
        });

        group.MapPut("/{id:guid}/people/{personId:int}", async (Guid id, int personId, UpdatePersonRequestBody body, HttpContext ctx, BudgetPeopleService budgetPeopleService, CancellationToken ct) =>
        {
            var person = await budgetPeopleService.UpdateBudgetPerson(CurrentUser.GetId(ctx), id, personId, body.Color, ct);
            return Results.Ok(new PersonResponse(person));
        });

        group.MapPut("/{id:guid}/people/{personId:int}/role", async (Guid id, int personId, UpdateRoleRequestBody body, HttpContext ctx, BudgetPeopleService budgetPeopleService, CancellationToken ct) =>
        {
            var person = await budgetPeopleService.UpdateBudgetPersonRole(CurrentUser.GetId(ctx), id, personId, body.Role, ct);
            return Results.Ok(new PersonResponse(person));
        });

        group.MapDelete("/{id:guid}/people/{personId:int}", async (
            Guid id, int personId, int? replacementPersonId, Guid? replacementPaymentMethodId,
            HttpContext ctx, BudgetPeopleService budgetPeopleService, CancellationToken ct) =>
        {
            await budgetPeopleService.RemoveBudgetPerson(CurrentUser.GetId(ctx), id, personId, replacementPersonId ?? 0, replacementPaymentMethodId, ct);
            return Results.Ok();
        });

        group.MapPut("/{id:guid}/my-preferences", async (Guid id, MyPreferencesRequestBody body, HttpContext ctx, BudgetProfileService budgetProfileService, CancellationToken ct) =>
        {
            var person = await budgetProfileService.UpdateMyBudgetPreferences(CurrentUser.GetId(ctx), id, body.PlanChartType, body.OverviewChartType, ct);
            return Results.Ok(new PersonResponse(person));
        });

        group.MapPut("/{id:guid}/my-manual-match-review-preference", async (Guid id, EnabledRequestBody body, HttpContext ctx, BudgetProfileService budgetProfileService, CancellationToken ct) =>
        {
            var person = await budgetProfileService.UpdateMyManualMatchReviewPreference(CurrentUser.GetId(ctx), id, body.Enabled, ct);
            return Results.Ok(new PersonResponse(person));
        });

        group.MapPut("/{id:guid}/my-focused-view-preference", async (Guid id, EnabledRequestBody body, HttpContext ctx, BudgetProfileService budgetProfileService, CancellationToken ct) =>
        {
            var person = await budgetProfileService.UpdateMyFocusedViewPreference(CurrentUser.GetId(ctx), id, body.Enabled, ct);
            return Results.Ok(new PersonResponse(person));
        });

        // ── Payment methods (list only — create/update/delete are top-level, see PaymentMethodEndpoints) ──
        group.MapGet("/{id:guid}/payment-methods", async (Guid id, HttpContext ctx, PaymentMethodService paymentMethodService, CancellationToken ct) =>
        {
            var methods = await paymentMethodService.ListPaymentMethods(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new MethodsResponse(methods));
        });

        // ── Income sources ───────────────────────────────────────────────
        group.MapPost("/{id:guid}/income-sources", async (Guid id, IncomeSourceRequestBody body, HttpContext ctx, IncomeService incomeService, CancellationToken ct) =>
        {
            var source = await incomeService.AddIncomeSource(CurrentUser.GetId(ctx), id, body.Name, body.IncomeType, body.DefaultAmount, body.Recurring, body.BudgetPersonId, body.PaymentFrequency, body.BeforeTax, body.AnchorDate, body.EarlyArrivalToleranceDays, body.AdjustForWeekends, body.StartsPeriod, ct);
            return Results.Ok(new IncomeSourceResponse(source));
        });

        group.MapGet("/{id:guid}/income-sources", async (Guid id, HttpContext ctx, IncomeService incomeService, CancellationToken ct) =>
        {
            var sources = await incomeService.ListIncomeSources(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new IncomeSourcesResponse(sources));
        });

        group.MapPut("/{id:guid}/income-sources/{sourceId:int}", async (
            Guid id, int sourceId, IncomeSourceRequestBody body, HttpContext ctx, IncomeService incomeService, CancellationToken ct) =>
        {
            var source = await incomeService.UpdateIncomeSource(CurrentUser.GetId(ctx), sourceId, id, body.Name, body.IncomeType, body.DefaultAmount, body.Recurring, body.BudgetPersonId, body.PaymentFrequency, body.BeforeTax, body.AnchorDate, body.EarlyArrivalToleranceDays, body.AdjustForWeekends, body.StartsPeriod, ct);
            return Results.Ok(new IncomeSourceResponse(source));
        });

        group.MapDelete("/{id:guid}/income-sources/{sourceId:int}", async (Guid id, int sourceId, HttpContext ctx, IncomeService incomeService, CancellationToken ct) =>
        {
            await incomeService.DeleteIncomeSource(CurrentUser.GetId(ctx), sourceId, id, ct);
            return Results.Ok();
        });

        // ── Savings sources ──────────────────────────────────────────────
        group.MapPost("/{id:guid}/savings-sources", async (Guid id, SavingsSourceRequestBody body, HttpContext ctx, SavingsService savingsService, CancellationToken ct) =>
        {
            var source = await savingsService.AddSavingsSource(CurrentUser.GetId(ctx), id, body.Name, body.Amount, body.BudgetPersonId, body.PaymentMethodId, body.PaymentDays ?? [], ct);
            return Results.Ok(new SavingsSourceResponse(source));
        });

        group.MapGet("/{id:guid}/savings-sources", async (Guid id, HttpContext ctx, SavingsService savingsService, CancellationToken ct) =>
        {
            var sources = await savingsService.ListSavingsSources(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new SavingsSourcesResponse(sources));
        });

        group.MapPut("/{id:guid}/savings-sources/{sourceId:int}", async (
            Guid id, int sourceId, SavingsSourceRequestBody body, HttpContext ctx, SavingsService savingsService, CancellationToken ct) =>
        {
            var source = await savingsService.UpdateSavingsSource(CurrentUser.GetId(ctx), sourceId, id, body.Name, body.Amount, body.BudgetPersonId, body.PaymentMethodId, body.PaymentDays ?? [], ct);
            return Results.Ok(new SavingsSourceResponse(source));
        });

        group.MapDelete("/{id:guid}/savings-sources/{sourceId:int}", async (Guid id, int sourceId, HttpContext ctx, SavingsService savingsService, CancellationToken ct) =>
        {
            await savingsService.DeleteSavingsSource(CurrentUser.GetId(ctx), sourceId, id, ct);
            return Results.Ok();
        });

        // ── Fixed expenses ───────────────────────────────────────────────
        group.MapPost("/{id:guid}/fixed-expenses", async (Guid id, FixedExpenseRequestBody body, HttpContext ctx, FixedExpenseService fixedExpenseService, CancellationToken ct) =>
        {
            var result = await fixedExpenseService.CreateFixedExpense(CurrentUser.GetId(ctx), id, body.ToFields(), ct);
            return Results.Ok(new FixedExpenseTransactionResponse(result.Expense, result.Transaction));
        });

        group.MapGet("/{id:guid}/fixed-expenses", async (Guid id, bool? focusedView, HttpContext ctx, FixedExpenseService fixedExpenseService, CancellationToken ct) =>
        {
            var fixedExpenses = await fixedExpenseService.ListFixedExpenses(CurrentUser.GetId(ctx), id, focusedView ?? false, ct);
            return Results.Ok(new FixedExpensesResponse(fixedExpenses));
        });

        group.MapGet("/{id:guid}/fixed-expenses/projection", async (Guid id, bool? focusedView, HttpContext ctx, FixedExpenseService fixedExpenseService, CancellationToken ct) =>
            Results.Ok(await fixedExpenseService.GetFixedExpenseProjection(CurrentUser.GetId(ctx), id, focusedView ?? false, ct)));

        group.MapPut("/{id:guid}/fixed-expenses/{feId:guid}", async (
            Guid id, Guid feId, FixedExpenseRequestBody body, HttpContext ctx, FixedExpenseService fixedExpenseService, CancellationToken ct) =>
        {
            var fixedExpense = await fixedExpenseService.UpdateFixedExpense(CurrentUser.GetId(ctx), feId, id, body.ToFields(), ct);
            return Results.Ok(new FixedExpenseResponse(fixedExpense));
        });

        group.MapDelete("/{id:guid}/fixed-expenses/{feId:guid}", async (Guid id, Guid feId, HttpContext ctx, FixedExpenseService fixedExpenseService, CancellationToken ct) =>
        {
            await fixedExpenseService.DeleteFixedExpense(CurrentUser.GetId(ctx), feId, id, ct);
            return Results.Ok();
        });

        group.MapPost("/{id:guid}/fixed-expenses/{feId:guid}/pay-in-full", async (
            Guid id, Guid feId, PayFixedExpenseInFullRequestBody body, HttpContext ctx, FixedExpenseService fixedExpenseService, CancellationToken ct) =>
        {
            var result = await fixedExpenseService.PayFixedExpenseInFull(CurrentUser.GetId(ctx), id, feId, body.Amount.ToDecimal(), body.PaidDate, ct);
            return Results.Ok(new TransactionFixedExpenseResponse(result.Transaction, result.Expense));
        });

        // ── Expense allocations ──────────────────────────────────────────
        group.MapGet("/{id:guid}/expense-allocations", async (Guid id, HttpContext ctx, ExpenseAllocationService expenseAllocationService, CancellationToken ct) =>
        {
            var allocations = await expenseAllocationService.ListExpenseAllocations(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new AllocationsResponse(allocations));
        });

        group.MapPut("/{id:guid}/expense-allocations", async (Guid id, UpsertExpenseAllocationRequestBody body, HttpContext ctx, ExpenseAllocationService expenseAllocationService, CancellationToken ct) =>
        {
            var allocation = await expenseAllocationService.UpsertExpenseAllocation(CurrentUser.GetId(ctx), id, body.CategoryId, body.BudgetPersonId, body.PlannedAmount, ct);
            return Results.Ok(new AllocationResponse(allocation));
        });

        group.MapDelete("/{id:guid}/expense-allocations/{allocationId:int}", async (Guid id, int allocationId, HttpContext ctx, ExpenseAllocationService expenseAllocationService, CancellationToken ct) =>
        {
            await expenseAllocationService.DeleteExpenseAllocation(CurrentUser.GetId(ctx), allocationId, id, ct);
            return Results.Ok();
        });

        // ── Transaction reviews (list only — mark/confirm/dismiss/create-from-tx live under /rest/v1/transactions, see TransactionEndpoints) ──
        group.MapGet("/{id:guid}/transaction-reviews", async (Guid id, HttpContext ctx, TransactionReviewService transactionReviewService, CancellationToken ct) =>
        {
            var reviews = await transactionReviewService.ListTransactionReviews(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new ReviewsResponse(reviews));
        });

        // Separate namespace — GET /rest/v1/budgets/{id}/periods is the
        // profile-scoped list; a single period is looked up by its own id.
        var periodGroup = app.MapGroup("/rest/v1/budget-periods").WithTags("budgets").RequireAuthorization();
        periodGroup.MapGet("/{id:guid}", async (Guid id, HttpContext ctx, BudgetPeriodService budgetPeriodService, CancellationToken ct) =>
        {
            var period = await budgetPeriodService.GetBudgetPeriod(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new PeriodResponse(period));
        });

        // ── Income entries ───────────────────────────────────────────────
        periodGroup.MapGet("/{id:guid}/income-entries", async (Guid id, HttpContext ctx, IncomeService incomeService, CancellationToken ct) =>
        {
            var entries = await incomeService.ListIncomeEntries(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new EntriesResponse(entries));
        });

        periodGroup.MapPut("/{id:guid}/income-entries/{entryId:int}", async (
            Guid id, int entryId, UpdateIncomeEntryRequestBody body, HttpContext ctx, IncomeService incomeService, CancellationToken ct) =>
        {
            var entry = await incomeService.UpdateIncomeEntry(CurrentUser.GetId(ctx), entryId, id, body.Amount, ct);
            return Results.Ok(new EntryResponse(entry));
        });

        // ── Reports ──────────────────────────────────────────────────────
        group.MapGet("/{id:guid}/reports/plan-scorecard", async (Guid id, int? periods, long? budgetPersonId, HttpContext ctx, ReportService reportService, CancellationToken ct) =>
            Results.Ok(await reportService.GetPlanScorecard(CurrentUser.GetId(ctx), id, periods ?? 6, budgetPersonId, ct)));

        group.MapGet("/{id:guid}/reports/category-trends", async (Guid id, int? periods, long? budgetPersonId, HttpContext ctx, ReportService reportService, CancellationToken ct) =>
            Results.Ok(await reportService.GetCategoryTrends(CurrentUser.GetId(ctx), id, periods ?? 6, budgetPersonId, ct)));

        // ── Expense summary ──────────────────────────────────────────────
        periodGroup.MapGet("/{id:guid}/expense-summary", async (Guid id, bool? focusedView, bool? includeBroughtIn, HttpContext ctx, ExpenseSummaryService expenseSummaryService, CancellationToken ct) =>
        {
            // includeBroughtIn is what Home has always sent; it now asks for the real cash figures.
            var summary = await expenseSummaryService.GetExpenseSummary(CurrentUser.GetId(ctx), id, focusedView ?? false, includeBroughtIn ?? false, ct);
            return Results.Ok(summary);
        });
    }

    internal sealed record CreateBudgetProfileRequestBody(string Name, string Cycle);
    internal sealed record UpdateBudgetProfileRequestBody(string Name, string Cycle);
    internal sealed record EnabledRequestBody(bool Enabled);
    internal sealed record UpdatePersonRequestBody(string Color);
    internal sealed record UpdateRoleRequestBody(string Role);
    internal sealed record PeriodSettingsRequestBody(string PeriodMode, int? PeriodCloseDay);
    internal sealed record MyPreferencesRequestBody(string? PlanChartType, string? OverviewChartType);
    internal sealed record NewPersonRequestBody(string UserName, Guid? UserId, string? Color);
    internal sealed record AddBudgetPeopleRequestBody(List<NewPersonRequestBody> People);

    internal sealed record IncomeSourceRequestBody(
        string Name, string IncomeType, Money DefaultAmount, bool Recurring,
        int? BudgetPersonId, string PaymentFrequency, bool BeforeTax,
        DateOnly? AnchorDate = null, int EarlyArrivalToleranceDays = 0, bool AdjustForWeekends = true, bool StartsPeriod = false);

    internal sealed record SavingsSourceRequestBody(string Name, Money Amount, int? BudgetPersonId, Guid? PaymentMethodId, int[]? PaymentDays);

    internal sealed record FixedExpenseRequestBody(
        string Name, Money PlannedAmount, int? CategoryId, Guid? PaymentMethodId,
        int DayOfMonth, int IntervalMonths, DateOnly? AnchorDate, string? FrequencyUnit,
        int IntervalWeeks, int DayOfWeek, DateOnly? EndDate, int TotalPayments, string? Flow = null)
    {
        public FixedExpenseFields ToFields() => new(
            Name, PlannedAmount, CategoryId, PaymentMethodId, DayOfMonth, IntervalMonths,
            AnchorDate, FrequencyUnit, IntervalWeeks, DayOfWeek, EndDate, TotalPayments, Flow);
    }

    internal sealed record PayFixedExpenseInFullRequestBody(Money Amount, DateOnly PaidDate);

    internal sealed record UpdateIncomeEntryRequestBody(Money Amount);

    internal sealed record UpsertExpenseAllocationRequestBody(int CategoryId, int? BudgetPersonId, Money PlannedAmount);
}
