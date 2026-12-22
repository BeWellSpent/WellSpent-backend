using WellSpent.Api.Auth;
using WellSpent.Application.Invites;
using WellSpent.Api.Json;

namespace WellSpent.Api.Endpoints;

public static class InviteEndpoints
{
    public static void MapInviteEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/invites").WithTags("invites");

        group.MapPost("", async (SendInviteRequestBody body, HttpContext ctx, InviteService inviteService, CancellationToken ct) =>
        {
            var invite = await inviteService.SendBudgetInvite(CurrentUser.GetId(ctx), body.BudgetProfileId, body.Email, body.Role, body.BudgetPersonId, ct);
            return Results.Ok(new InviteResponse(invite));
        }).RequireAuthorization();

        group.MapGet("", async (Guid budgetProfileId, HttpContext ctx, InviteService inviteService, CancellationToken ct) =>
        {
            var invites = await inviteService.ListBudgetInvites(CurrentUser.GetId(ctx), budgetProfileId, ct);
            return Results.Ok(new InvitesResponse(invites));
        }).RequireAuthorization();

        group.MapPost("/{id:guid}/cancel", async (Guid id, HttpContext ctx, InviteService inviteService, CancellationToken ct) =>
        {
            await inviteService.CancelBudgetInvite(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok();
        }).RequireAuthorization();

        // Separate namespace from /invites/{id} (admin-id-scoped management)
        // rather than /invites/by-token/{token} — the two look structurally
        // ambiguous to an OpenAPI path matcher (same segment depth, {id} vs a
        // literal at the same position). See openapi/v1/wellspent.yaml.
        var tokenGroup = app.MapGroup("/rest/v1/invite-tokens").WithTags("invites");

        // Public — no auth required. Drives the invite preview page shown
        // before the user authenticates.
        tokenGroup.MapGet("/{token:guid}", async (Guid token, InviteService inviteService, CancellationToken ct) =>
        {
            var invite = await inviteService.GetBudgetInvite(token, ct);
            return Results.Ok(new InviteResponse(invite));
        });

        tokenGroup.MapPost("/{token:guid}/accept", async (Guid token, HttpContext ctx, InviteService inviteService, CancellationToken ct) =>
        {
            var budgetProfileId = await inviteService.AcceptBudgetInvite(CurrentUser.GetId(ctx), token, ct);
            return Results.Ok(new BudgetProfileIdResponse(budgetProfileId));
        }).RequireAuthorization();
    }

    internal sealed record SendInviteRequestBody(Guid BudgetProfileId, string Email, string Role, int? BudgetPersonId);
}
