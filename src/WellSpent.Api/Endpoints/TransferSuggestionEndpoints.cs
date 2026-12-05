using MediatR;
using WellSpent.Api.Auth;
using WellSpent.Application.TransferSuggestions.ListTransferSuggestions;
using WellSpent.Application.TransferSuggestions.ResolveTransferSuggestion;

namespace WellSpent.Api.Endpoints;

public static class TransferSuggestionEndpoints
{
    public static void MapTransferSuggestionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/rest/v1/budgets/{id:guid}/transfer-suggestions", async (Guid id, HttpContext ctx, ISender sender, CancellationToken ct) =>
        {
            var suggestions = await sender.Send(new ListTransferSuggestionsQuery(CurrentUser.GetId(ctx), id), ct);
            return Results.Ok(new { suggestions });
        }).WithTags("transfer-suggestions").RequireAuthorization();

        app.MapPost("/rest/v1/transfer-suggestions/{id:guid}/resolve", async (Guid id, ResolveBody body, HttpContext ctx, ISender sender, CancellationToken ct) =>
        {
            await sender.Send(new ResolveTransferSuggestionCommand(CurrentUser.GetId(ctx), id, body.Resolution, body.LeaveOut), ct);
            return Results.Ok();
        }).WithTags("transfer-suggestions").RequireAuthorization();
    }

    private sealed record ResolveBody(string Resolution, List<Guid>? LeaveOut = null);
}
