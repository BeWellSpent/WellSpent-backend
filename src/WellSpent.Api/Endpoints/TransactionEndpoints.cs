using WellSpent.Api.Auth;
using WellSpent.Application.Common;
using WellSpent.Application.FixedExpenses;
using WellSpent.Application.Transactions;
using WellSpent.Application.TransactionReviews;
using WellSpent.Api.Json;

namespace WellSpent.Api.Endpoints;

public static class TransactionEndpoints
{
    public static void MapTransactionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/transactions").WithTags("transactions").RequireAuthorization();

        group.MapGet("", async (
            Guid budgetPeriodId, int? categoryId, string? transactionType, bool? focusedView,
            HttpContext ctx, TransactionService transactionService, CancellationToken ct) =>
        {
            var result = await transactionService.ListTransactions(CurrentUser.GetId(ctx), budgetPeriodId, categoryId, transactionType, focusedView ?? false, ct);
            return Results.Ok(new TransactionsResponse(result));
        });

        group.MapPost("", async (CreateTransactionRequestBody body, HttpContext ctx, TransactionService transactionService, CancellationToken ct) =>
        {
            var transaction = await transactionService.CreateTransaction(CurrentUser.GetId(ctx), body.Name, body.Amount, body.PlannedAmount, body.Date, body.RenewalDate, body.BudgetPeriodId, body.CategoryId, body.PaymentMethodId, body.TransactionFrequency, body.TransactionType, body.Flow, ct);
            return Results.Ok(new TransactionResponse(transaction));
        });

        group.MapPut("/{id:guid}", async (Guid id, UpdateTransactionRequestBody body, HttpContext ctx, TransactionService transactionService, CancellationToken ct) =>
        {
            var transaction = await transactionService.UpdateTransaction(CurrentUser.GetId(ctx), id, body.Name, body.Amount, body.PlannedAmount, body.Date, body.CategoryId, body.PaymentMethodId, body.TransactionFrequency, body.TransactionType, body.Flow, ct);
            return Results.Ok(new TransactionResponse(transaction));
        });

        group.MapDelete("/{id:guid}", async (Guid id, HttpContext ctx, TransactionService transactionService, CancellationToken ct) =>
        {
            await transactionService.DeleteTransaction(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok();
        });

        group.MapPost("/{id:guid}/mark-paid", async (Guid id, MarkPaidRequestBody body, HttpContext ctx, TransactionService transactionService, CancellationToken ct) =>
        {
            var transaction = await transactionService.MarkTransactionAsPaid(CurrentUser.GetId(ctx), id, body.BudgetPeriodId, body.PaidAmount, body.PaidDate, ct);
            return Results.Ok(new TransactionResponse(transaction));
        });

        group.MapPost("/{id:guid}/unmark-paid", async (Guid id, BudgetPeriodRequestBody body, HttpContext ctx, TransactionService transactionService, CancellationToken ct) =>
        {
            var transaction = await transactionService.UnmarkTransactionAsPaid(CurrentUser.GetId(ctx), id, body.BudgetPeriodId, ct);
            return Results.Ok(new TransactionResponse(transaction));
        });

        group.MapPut("/{id:guid}/excluded", async (Guid id, SetExcludedRequestBody body, HttpContext ctx, TransactionService transactionService, CancellationToken ct) =>
        {
            var transaction = await transactionService.SetTransactionExcluded(CurrentUser.GetId(ctx), id, body.BudgetPeriodId, body.Excluded, ct);
            return Results.Ok(new TransactionResponse(transaction));
        });

        group.MapPut("/{id:guid}/period", async (Guid id, SetTransactionPeriodRequestBody body, HttpContext ctx, TransactionService transactionService, CancellationToken ct) =>
        {
            var transaction = await transactionService.SetTransactionPeriod(CurrentUser.GetId(ctx), id, body.BudgetPeriodId, body.NewBudgetPeriodId, ct);
            return Results.Ok(new TransactionResponse(transaction));
        });

        group.MapPost("/{id:guid}/installment-plan", async (
            Guid id, Guid budgetPeriodId, CreateInstallmentPlanRequestBody body, HttpContext ctx, FixedExpenseService fixedExpenseService, CancellationToken ct) =>
        {
            var result = await fixedExpenseService.CreateInstallmentPlan(CurrentUser.GetId(ctx), id, budgetPeriodId, body.FirstPaymentDate, body.TotalPayments, body.EndDate, ct);
            return Results.Ok(new FixedExpenseTransactionResponse(result.Expense, result.Transaction));
        });

        group.MapDelete("/{id:guid}/installment-plan", async (Guid id, Guid budgetPeriodId, HttpContext ctx, FixedExpenseService fixedExpenseService, CancellationToken ct) =>
        {
            var transaction = await fixedExpenseService.DeleteInstallmentPlan(CurrentUser.GetId(ctx), id, budgetPeriodId, ct);
            return Results.Ok(new TransactionResponse(transaction));
        });

        group.MapPost("/{id:guid}/flag-for-review", async (Guid id, FlagForReviewRequestBody body, HttpContext ctx, TransactionReviewService transactionReviewService, CancellationToken ct) =>
        {
            var review = await transactionReviewService.MarkTransactionForReview(CurrentUser.GetId(ctx), id, body.MatchedTransactionId, body.BudgetProfileId, ct);
            return Results.Ok(new ReviewResponse(review));
        });

        group.MapPost("/{id:guid}/fixed-expense", async (
            Guid id, Guid budgetPeriodId, CreateFixedExpenseFromTransactionRequestBody body, HttpContext ctx, FixedExpenseService fixedExpenseService, CancellationToken ct) =>
        {
            var result = await fixedExpenseService.CreateFixedExpenseFromTransaction(CurrentUser.GetId(ctx), id, budgetPeriodId, body.Name ?? "", body.AnchorDate, body.FrequencyUnit, body.IntervalMonths, body.IntervalWeeks, body.DayOfWeek, ct);
            return Results.Ok(new FixedExpenseTransactionResponse(result.Expense, result.Transaction));
        });

        // Separate namespace — reviews are addressed by their own id, not nested under a transaction.
        var reviewGroup = app.MapGroup("/rest/v1/transaction-reviews").WithTags("transactions").RequireAuthorization();

        reviewGroup.MapPost("/{id:guid}/confirm", async (Guid id, HttpContext ctx, TransactionReviewService transactionReviewService, CancellationToken ct) =>
        {
            await transactionReviewService.ConfirmTransactionReview(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok();
        });

        reviewGroup.MapPost("/{id:guid}/dismiss", async (Guid id, HttpContext ctx, TransactionReviewService transactionReviewService, CancellationToken ct) =>
        {
            await transactionReviewService.DismissTransactionReview(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok();
        });
    }

    internal sealed record CreateTransactionRequestBody(
        string? Name, Money Amount, Money PlannedAmount, DateOnly? Date, DateOnly? RenewalDate,
        Guid? BudgetPeriodId, int? CategoryId, Guid? PaymentMethodId, string? TransactionFrequency, string? TransactionType, string? Flow = null);

    internal sealed record UpdateTransactionRequestBody(
        string? Name, Money Amount, Money PlannedAmount, DateOnly? Date,
        int? CategoryId, Guid? PaymentMethodId, string? TransactionFrequency, string? TransactionType, string? Flow = null);

    internal sealed record MarkPaidRequestBody(Guid BudgetPeriodId, Money PaidAmount, DateOnly PaidDate);
    internal sealed record BudgetPeriodRequestBody(Guid BudgetPeriodId);
    internal sealed record SetExcludedRequestBody(Guid BudgetPeriodId, bool Excluded);
    internal sealed record SetTransactionPeriodRequestBody(Guid BudgetPeriodId, Guid NewBudgetPeriodId);
    internal sealed record CreateInstallmentPlanRequestBody(DateOnly FirstPaymentDate, int TotalPayments, DateOnly? EndDate);
    internal sealed record FlagForReviewRequestBody(Guid MatchedTransactionId, Guid BudgetProfileId);

    internal sealed record CreateFixedExpenseFromTransactionRequestBody(
        string? Name, DateOnly? AnchorDate, string? FrequencyUnit, int IntervalMonths, int IntervalWeeks, int DayOfWeek);
}
