using WellSpent.Application.AppAttest;

namespace WellSpent.Api.Endpoints;

/// <summary>Public: an app attests its key before it has an account (#121).</summary>
public static class AppAttestEndpoints
{
    public static void MapAppAttestEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/app-attest").WithTags("auth");

        group.MapPost("/challenge", async (AppAttestService appAttestService, CancellationToken ct) =>
        {
            var result = await appAttestService.CreateAppAttestChallenge(ct);
            return Results.Ok(new { challenge = result.Challenge, expiresAt = result.ExpiresAt });
        });

        group.MapPost("/keys", async (AppAttestKeyRequestBody body, AppAttestService appAttestService, CancellationToken ct) =>
        {
            await appAttestService.RegisterAppAttestKey(body.KeyId, body.Attestation, body.Challenge, ct);
            return Results.NoContent();
        });
    }

    private sealed record AppAttestKeyRequestBody(string KeyId, string Attestation, string Challenge);
}
