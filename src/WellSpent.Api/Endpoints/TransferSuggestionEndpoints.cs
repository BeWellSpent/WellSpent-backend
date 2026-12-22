using WellSpent.Api.Auth;
using WellSpent.Application.TransferSuggestions;
using WellSpent.Api.Json;

namespace WellSpent.Api.Endpoints;

public static class TransferSuggestionEndpoints
{
    public static void MapTransferSuggestionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/rest/v1/budgets/{id:guid}/transfer-suggestions", async (Guid id, HttpContext ctx, TransferSuggestionService transferSuggestionService, CancellationToken ct) =>
        {
            var suggestions = await transferSuggestionService.ListTransferSuggestions(CurrentUser.GetId(ctx), id, ct);
            return Results.Ok(new SuggestionsResponse(suggestions));
        }).WithTags("transfer-suggestions").RequireAuthorization();

        app.MapPost("/rest/v1/transfer-suggestions/{id:guid}/resolve", async (Guid id, ResolveBody body, HttpContext ctx, TransferSuggestionService transferSuggestionService, CancellationToken ct) =>
        {
            await transferSuggestionService.ResolveTransferSuggestion(CurrentUser.GetId(ctx), id, body.Resolution, body.LeaveOut, ct);
            return Results.Ok();
        }).WithTags("transfer-suggestions").RequireAuthorization();
    }

    internal sealed record ResolveBody(string Resolution, List<Guid>? LeaveOut = null);
}
