using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using WellSpent.Api;
using WellSpent.Api.Endpoints;
using WellSpent.Application.Abstractions;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Api.Tests;

public sealed class PublicSurfaceLimitsTests
{
    [Theory]
    [InlineData("/health", "Exempt")]
    [InlineData("/Health", "Exempt")]
    [InlineData("/health/db", "Default")]
    [InlineData("/health/anything", "Default")]
    [InlineData("/webhooks/plaid", "Webhook")]
    [InlineData("/rest/v1/auth/login", "Default")]
    public void OnlyTheBareHealthProbeIsExempt(string path, string expected)
    {
        Assert.Equal(expected, RateLimitPolicy.Classify(new PathString(path)).ToString());
    }

    [Fact]
    public async Task UnsignedWebhook_IsRejectedBeforeItsBodyIsRead()
    {
        var verifier = new CountingVerifier();
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new ThrowingStream();

        await Assert.ThrowsAsync<UnauthorizedException>(() => WebhookEndpoints.HandlePlaidWebhookAsync(
            ctx, verifier, null!, NullLogger<WebhookEndpoints.WebhookLogCategory>.Instance, CancellationToken.None));

        Assert.Equal(0, verifier.Calls);
    }

    private sealed class CountingVerifier : IPlaidWebhookVerifier
    {
        public int Calls { get; private set; }
        public Task<bool> VerifyAsync(string verificationHeader, byte[] rawBody, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(false);
        }
    }

    private sealed class ThrowingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("the body must not be read");
    }
}
