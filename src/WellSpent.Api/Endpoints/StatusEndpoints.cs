using WellSpent.Api.Auth;
using WellSpent.Application.Status;
using WellSpent.Api.Json;

namespace WellSpent.Api.Endpoints;

public static class StatusEndpoints
{
    public static void MapStatusEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/status").WithTags("status");

        // Public — a signed-out visitor on a broken login screen is one of
        // the people who most needs to read it. Same path/shape as the
        // existing Go REST endpoint.
        group.MapGet("/banner", async (StatusBannerService statusBannerService, CancellationToken ct) =>
        {
            var banner = await statusBannerService.GetActiveStatusBanner(ct);
            return Results.Ok(new BannerResponse(banner));
        });

        // The three below are superuser-only — enforced in the handler, not
        // just the route, mirroring Go's assertSuperuser. No admin UI: these
        // are called directly during an incident.
        var operatorGroup = group.MapGroup("/banners").RequireAuthorization();

        operatorGroup.MapPost("", async (CreateStatusBannerRequestBody body, HttpContext ctx, StatusBannerService statusBannerService, CancellationToken ct) =>
        {
            var banner = await statusBannerService.CreateStatusBanner(CurrentUser.GetId(ctx), body.Severity, body.Message, body.StartsAt, body.EndsAt, ct);
            return Results.Ok(new BannerResponse(banner));
        });

        operatorGroup.MapGet("", async (int? limit, HttpContext ctx, StatusBannerService statusBannerService, CancellationToken ct) =>
        {
            var banners = await statusBannerService.ListStatusBanners(CurrentUser.GetId(ctx), limit ?? 0, ct);
            return Results.Ok(new BannersResponse(banners));
        });

        operatorGroup.MapPost("/{id:guid}/expire", async (Guid id, HttpContext ctx, StatusBannerService statusBannerService, CancellationToken ct) =>
        {
            var banner = await statusBannerService.ExpireStatusBanner(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new BannerResponse(banner));
        });
    }

    internal sealed record CreateStatusBannerRequestBody(
        string Severity, Dictionary<string, string> Message, DateTime? StartsAt, DateTime EndsAt);
}
