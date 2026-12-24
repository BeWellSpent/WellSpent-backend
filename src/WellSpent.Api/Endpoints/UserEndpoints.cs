using WellSpent.Api.Auth;
using WellSpent.Application.Users;

namespace WellSpent.Api.Endpoints;

public static class UserEndpoints
{
    public static void MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/users").WithTags("users").RequireAuthorization();

        group.MapGet("/me", async (HttpContext ctx, UserService userService, CancellationToken ct) =>
        {
            var user = await userService.GetMe(CurrentUser.GetId(ctx), ct);
            return Results.Ok(new UserResponse(user));
        });

        group.MapPut("/me", async (UpdateMeRequestBody body, HttpContext ctx, UserService userService, CancellationToken ct) =>
        {
            var user = await userService.UpdateMe(CurrentUser.GetId(ctx), body.FirstName, body.LastName, body.CountryCode, body.StateCode, body.FilingStatus, body.TaxPaymentFrequency, body.Language, body.Currency, ct);
            return Results.Ok(new UserResponse(user));
        });

        group.MapPost("/me/change-password", async (ChangePasswordRequestBody body, HttpContext ctx, UserService userService, CancellationToken ct) =>
        {
            await userService.ChangePassword(CurrentUser.GetId(ctx), body.CurrentPassword, body.NewPassword, ct);
            return Results.Ok();
        });

        group.MapPost("/me/change-email", async (ChangeEmailRequestBody body, HttpContext ctx, UserService userService, CancellationToken ct) =>
        {
            var user = await userService.ChangeEmail(CurrentUser.GetId(ctx), body.NewEmail, body.CurrentPassword, ct);
            return Results.Ok(new UserResponse(user));
        });

        group.MapPost("/me/delete", async (DeleteAccountRequestBody body, HttpContext ctx, UserService userService, CancellationToken ct) =>
        {
            await userService.DeleteMe(CurrentUser.GetId(ctx), new OwnershipProof(body.CurrentPassword, body.AppleIdentityToken, body.GoogleCode, body.GoogleCodeVerifier, body.AppleNonce), ct);
            return Results.Ok();
        });
    }

    internal sealed record UpdateMeRequestBody(
        string FirstName, string LastName, string CountryCode, string StateCode,
        int FilingStatus, int TaxPaymentFrequency, string Language, string Currency);

    internal sealed record ChangePasswordRequestBody(string CurrentPassword, string NewPassword);

    internal sealed record ChangeEmailRequestBody(string NewEmail, string CurrentPassword);

    internal sealed record DeleteAccountRequestBody(string? CurrentPassword, string? AppleIdentityToken, string? GoogleCode, string? GoogleCodeVerifier = null, string? AppleNonce = null);

    internal sealed record UserResponse(UserDto User);
}
