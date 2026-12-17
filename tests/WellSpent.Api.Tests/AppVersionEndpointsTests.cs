using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using WellSpent.Api.Endpoints;
using Xunit;

namespace WellSpent.Api.Tests;

public sealed class AppVersionEndpointsTests
{
    [Fact]
    public void SetsPublicCacheHeadersAndAnETag()
    {
        var ctx = new DefaultHttpContext();

        var result = AppVersionEndpoints.CacheableJson(ctx, new { policy = new { minimumBuild = 154 } });

        Assert.IsType<ContentHttpResult>(result);
        Assert.Equal("public, max-age=60", ctx.Response.Headers.CacheControl.ToString());
        Assert.Matches("^\"[0-9a-f]{16}\"$", ctx.Response.Headers.ETag.ToString());
    }

    [Fact]
    public void AMatchingIfNoneMatch_Gets304()
    {
        var first = new DefaultHttpContext();
        AppVersionEndpoints.CacheableJson(first, new { policy = new { minimumBuild = 154 } });
        var again = new DefaultHttpContext();
        again.Request.Headers.IfNoneMatch = first.Response.Headers.ETag;

        var result = AppVersionEndpoints.CacheableJson(again, new { policy = new { minimumBuild = 154 } });

        Assert.Equal(304, Assert.IsType<StatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public void ADifferentBody_HasADifferentETag_SoARaisedMinimumReachesClients()
    {
        var a = new DefaultHttpContext();
        var b = new DefaultHttpContext();

        AppVersionEndpoints.CacheableJson(a, new { policy = new { minimumBuild = 154 } });
        AppVersionEndpoints.CacheableJson(b, new { policy = new { minimumBuild = 155 } });

        Assert.NotEqual(a.Response.Headers.ETag.ToString(), b.Response.Headers.ETag.ToString());
    }
}
