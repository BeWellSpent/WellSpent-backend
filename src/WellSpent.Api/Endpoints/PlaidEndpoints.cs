using WellSpent.Api.Auth;
using WellSpent.Application.Plaid;

namespace WellSpent.Api.Endpoints;

public static class PlaidEndpoints
{
    public static void MapPlaidEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/plaid").WithTags("plaid").RequireAuthorization();

        group.MapPost("/link-token", async (CreateLinkTokenRequestBody body, HttpContext ctx, PlaidService plaidService, CancellationToken ct) =>
        {
            var token = await plaidService.CreateLinkToken(CurrentUser.GetId(ctx), body.BudgetProfileId, body.ConnectionId, body.RedirectUri ?? "", ct);
            return Results.Ok(new { linkToken = token.LinkToken, expiration = token.Expiration });
        });

        group.MapGet("/connections", async (Guid? budgetProfileId, HttpContext ctx, PlaidService plaidService, CancellationToken ct) =>
        {
            var result = await plaidService.GetPlaidConnections(CurrentUser.GetId(ctx), budgetProfileId, ct);
            return Results.Ok(new { connections = result.Connections, warnings = result.Warnings });
        });

        group.MapPost("/connections", async (ExchangePublicTokenRequestBody body, HttpContext ctx, PlaidService plaidService, CancellationToken ct) =>
        {
            var connection = await plaidService.ExchangePublicToken(CurrentUser.GetId(ctx), body.BudgetProfileId, body.PublicToken, ct);
            return Results.Ok(new { connection });
        });

        group.MapDelete("/connections/{id:guid}", async (Guid id, HttpContext ctx, PlaidService plaidService, CancellationToken ct) =>
        {
            await plaidService.DisconnectPlaid(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok();
        });

        group.MapPost("/connections/{id:guid}/refresh-accounts", async (Guid id, HttpContext ctx, PlaidService plaidService, CancellationToken ct) =>
        {
            var connection = await plaidService.RefreshPlaidAccounts(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new { connection });
        });

        group.MapPost("/connections/{id:guid}/sync", async (Guid id, HttpContext ctx, PlaidService plaidService, CancellationToken ct) =>
        {
            var connection = await plaidService.SyncPlaidConnection(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new { connection });
        });

        group.MapPost("/connections/{id:guid}/resync", async (Guid id, HttpContext ctx, PlaidService plaidService, CancellationToken ct) =>
        {
            var connection = await plaidService.ResyncPlaidConnection(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new { connection });
        });
    }

    private sealed record CreateLinkTokenRequestBody(Guid BudgetProfileId, Guid? ConnectionId, string? RedirectUri);
    private sealed record ExchangePublicTokenRequestBody(string PublicToken, Guid BudgetProfileId);
}
