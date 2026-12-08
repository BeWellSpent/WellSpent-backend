using WellSpent.Application.AppAttest;
using WellSpent.Application.Auth;

namespace WellSpent.Api.Endpoints;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/auth").WithTags("auth");

        group.MapPost("/register", async (RegisterRequestBody body, HttpContext http, AuthService authService, CancellationToken ct) =>
        {
            var result = await authService.Register(body.Email, body.Password, body.FirstName, body.LastName, body.CountryCode, body.StateCode, body.Language, body.Currency, body.CaptchaToken, body.DeviceId, ClientIp(http), body.AppAttest, body.AppAttestUnavailable, ct);
            return Results.Ok(new TokenResponse(result.AccessToken, "bearer", result.ExpiresIn, result.RefreshToken));
        });

        group.MapPost("/login", async (LoginRequestBody body, HttpContext http, AuthService authService, CancellationToken ct) =>
        {
            var result = await authService.Login(body.Email, body.Password, body.RememberMe, body.DeviceId, ClientIp(http), body.AppAttest, body.AppAttestUnavailable, ct);
            return Results.Ok(new LoginResponse(result.AccessToken, "bearer", result.ExpiresIn, result.Language, result.Currency, result.RefreshToken));
        });

        // No bearer token required — the refresh token itself is proof of which session is being closed.
        group.MapPost("/logout", async (LogoutRequestBody body, AuthService authService, CancellationToken ct) =>
        {
            await authService.Logout(body.RefreshToken, ct);
            return Results.Ok();
        });

        group.MapPost("/refresh-token", async (RefreshTokenRequestBody body, AuthService authService, CancellationToken ct) =>
        {
            var result = await authService.RefreshToken(body.RefreshToken, body.DeviceId, ct);
            return Results.Ok(result);
        });

        group.MapGet("/google/url", async (string state, AuthService authService, CancellationToken ct) =>
        {
            var url = await authService.GetGoogleAuthUrl(state, ct);
            return Results.Ok(new { url });
        });

        group.MapPost("/google/exchange", async (GoogleExchangeRequestBody body, AuthService authService, CancellationToken ct) =>
        {
            var result = await authService.ExchangeGoogleCode(body.Code, body.RedirectUri, body.Language, body.Currency, body.DeviceId, ct);
            return Results.Ok(new OAuthSignInResponse(result.AccessToken, result.ExpiresIn, result.IsNewUser, result.Language, result.Currency, result.RefreshToken));
        });

        group.MapPost("/apple/sign-in", async (AppleSignInRequestBody body, AuthService authService, CancellationToken ct) =>
        {
            var result = await authService.SignInWithApple(body.IdentityToken, body.AuthorizationCode, body.FirstName, body.LastName, body.Language, body.Currency, body.DeviceId, ct);
            return Results.Ok(new OAuthSignInResponse(result.AccessToken, result.ExpiresIn, result.IsNewUser, result.Language, result.Currency, result.SessionRefreshToken));
        });

        group.MapPost("/verify-email", async (VerifyEmailRequestBody body, AuthService authService, CancellationToken ct) =>
        {
            await authService.VerifyEmail(body.Token, ct);
            return Results.Ok(new { success = true });
        });

        group.MapPost("/resend-verification-email", async (ResendVerificationEmailRequestBody body, HttpContext http, AuthService authService, CancellationToken ct) =>
        {
            await authService.ResendVerificationEmail(body.Email, ClientIp(http), ct);
            return Results.Ok();
        });
    }

    // After UseForwardedHeaders, so behind Cloud Run this is the caller, not Google's front end.
    private static string ClientIp(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private sealed record RegisterRequestBody(
        string Email, string Password, string FirstName, string LastName,
        string CountryCode, string StateCode, string Language, string Currency, string CaptchaToken, string DeviceId,
        AppAttestProof? AppAttest, string? AppAttestUnavailable);

    private sealed record LoginRequestBody(
        string Email, string Password, bool RememberMe, string DeviceId, AppAttestProof? AppAttest, string? AppAttestUnavailable);

    private sealed record LogoutRequestBody(string RefreshToken);

    private sealed record RefreshTokenRequestBody(string RefreshToken, string DeviceId);

    private sealed record GoogleExchangeRequestBody(string Code, string RedirectUri, string Language, string Currency, string DeviceId);

    private sealed record AppleSignInRequestBody(
        string IdentityToken, string AuthorizationCode, string FirstName, string LastName, string Language, string Currency, string DeviceId);

    private sealed record VerifyEmailRequestBody(string Token);

    private sealed record ResendVerificationEmailRequestBody(string Email);

    private sealed record TokenResponse(string AccessToken, string TokenType, long ExpiresIn, string RefreshToken);

    private sealed record LoginResponse(string AccessToken, string TokenType, long ExpiresIn, string Language, string Currency, string RefreshToken);

    private sealed record OAuthSignInResponse(string AccessToken, long ExpiresIn, bool IsNewUser, string Language, string Currency, string RefreshToken);
}
