using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using WellSpent.Api.Endpoints;
using WellSpent.Api.Json;
using WellSpent.Application.AppVersion;
using Xunit;

namespace WellSpent.Api.Tests;

public sealed class AppVersionEndpointsTests
{
    private static AppVersionPolicyResponse Body(int build) => new(new AppVersionPolicyDto("ios", build, "https://example.com/app"));

    private static IResult Cache(HttpContext ctx, AppVersionPolicyResponse body) =>
        AppVersionEndpoints.CacheableJson(ctx, body, ApiJsonContext.Default.AppVersionPolicyResponse);

    [Fact]
    public void SetsPublicCacheHeadersAndAnETag()
    {
        var ctx = new DefaultHttpContext();

        var result = Cache(ctx, Body(154));

        Assert.IsType<ContentHttpResult>(result);
        Assert.Equal("public, max-age=60", ctx.Response.Headers.CacheControl.ToString());
        Assert.Matches("^\"[0-9a-f]{16}\"$", ctx.Response.Headers.ETag.ToString());
    }

    [Fact]
    public void AMatchingIfNoneMatch_Gets304()
    {
        var first = new DefaultHttpContext();
        Cache(first, Body(154));
        var again = new DefaultHttpContext();
        again.Request.Headers.IfNoneMatch = first.Response.Headers.ETag;

        var result = Cache(again, Body(154));

        Assert.Equal(304, Assert.IsType<StatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public void ADifferentBody_HasADifferentETag_SoARaisedMinimumReachesClients()
    {
        var a = new DefaultHttpContext();
        var b = new DefaultHttpContext();

        Cache(a, Body(154));
        Cache(b, Body(155));

        Assert.NotEqual(a.Response.Headers.ETag.ToString(), b.Response.Headers.ETag.ToString());
    }
}
