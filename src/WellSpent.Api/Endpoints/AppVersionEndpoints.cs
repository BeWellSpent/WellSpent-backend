using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Net.Http.Headers;
using WellSpent.Api.Json;
using WellSpent.Application.AppVersion;

namespace WellSpent.Api.Endpoints;

public static class AppVersionEndpoints
{
    /// <summary>Short on purpose: raising the minimum should reach clients within a minute, and clients re-ask on every foreground.</summary>
    private const int MaxAgeSeconds = 60;

    public static void MapAppVersionEndpoints(this IEndpointRouteBuilder app)
    {
        // Public — a signed-out user on the login screen must be stopped too. Falls under the global per-IP limiter.
        app.MapGet("/rest/v1/app/version-policy", async (string platform, HttpContext ctx, AppVersionPolicyService service, CancellationToken ct) =>
        {
            var policy = await service.GetPolicyAsync(platform, ct);
            return CacheableJson(ctx, new AppVersionPolicyResponse(policy), ApiJsonContext.Default.AppVersionPolicyResponse);
        }).WithTags("app");
    }

    /// <summary>Public cache headers plus an ETag over the body, answering a matching If-None-Match with 304.</summary>
    public static IResult CacheableJson<T>(HttpContext ctx, T body, JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(body, typeInfo);
        var etag = $"\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16].ToLowerInvariant()}\"";

        ctx.Response.Headers[HeaderNames.ETag] = etag;
        ctx.Response.Headers[HeaderNames.CacheControl] = $"public, max-age={MaxAgeSeconds}";

        if (ctx.Request.Headers.IfNoneMatch.Contains(etag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        return Results.Content(json, "application/json");
    }
}
