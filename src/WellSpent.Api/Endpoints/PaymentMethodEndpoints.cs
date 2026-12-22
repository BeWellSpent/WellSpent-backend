using WellSpent.Application.Common;
using WellSpent.Api.Auth;
using WellSpent.Application.PaymentMethods;
using WellSpent.Api.Json;

namespace WellSpent.Api.Endpoints;

public static class PaymentMethodEndpoints
{
    /// <summary>
    /// Create/Update/Delete only — ListPaymentMethods is budget-scoped and
    /// lives on BudgetEndpoints' existing /rest/v1/budgets group instead of a
    /// second MapGroup("/rest/v1/budgets") here.
    /// </summary>
    public static void MapPaymentMethodEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/payment-methods").WithTags("payment-methods").RequireAuthorization();

        group.MapPost("", async (CreatePaymentMethodRequestBody body, HttpContext ctx, PaymentMethodService paymentMethodService, CancellationToken ct) =>
        {
            var method = await paymentMethodService.CreatePaymentMethod(CurrentUser.GetId(ctx), body.Name, body.Type, body.BudgetPersonId, body.Color, body.OpeningBalance?.ToDecimal(), body.OpeningBalanceDate, ct);
            return Results.Ok(new MethodResponse(method));
        });

        group.MapPut("/{id:guid}", async (Guid id, UpdatePaymentMethodRequestBody body, HttpContext ctx, PaymentMethodService paymentMethodService, CancellationToken ct) =>
        {
            var method = await paymentMethodService.UpdatePaymentMethod(CurrentUser.GetId(ctx), id, body.Name, body.Color, body.Alias ?? "", ct);
            return Results.Ok(new MethodResponse(method));
        });

        group.MapPut("/{id:guid}/opening-balance", async (Guid id, SetOpeningBalanceRequestBody body, HttpContext ctx, PaymentMethodService paymentMethodService, CancellationToken ct) =>
        {
            var method = await paymentMethodService.SetPaymentMethodOpeningBalance(CurrentUser.GetId(ctx), id, body.OpeningBalance.ToDecimal(), body.OpeningBalanceDate, ct);
            return Results.Ok(new MethodResponse(method));
        });

        group.MapDelete("/{id:guid}", async (Guid id, Guid replacementId, Guid budgetProfileId, HttpContext ctx, PaymentMethodService paymentMethodService, CancellationToken ct) =>
        {
            await paymentMethodService.DeletePaymentMethod(CurrentUser.GetId(ctx), id, replacementId, budgetProfileId, ct);
            return Results.Ok();
        });
    }

    internal sealed record CreatePaymentMethodRequestBody(string Name, string Type, int BudgetPersonId, string Color, Money? OpeningBalance = null, DateOnly? OpeningBalanceDate = null);
    internal sealed record SetOpeningBalanceRequestBody(Money OpeningBalance, DateOnly OpeningBalanceDate);
    internal sealed record UpdatePaymentMethodRequestBody(string Name, string Color, string? Alias);
}
