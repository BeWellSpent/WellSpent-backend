using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure.Configuration;
using WellSpent.Infrastructure.ExternalServices;

namespace WellSpent.Infrastructure.Tests.ExternalServices;

public sealed class GoogleOAuthPkceTests
{
    private const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
    private static readonly string Verifier = new('a', 43);

    // Never reaches Google: every request gets a 400.
    private sealed class RejectingHandler : HttpMessageHandler
    {
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);
        }
    }

    private static GoogleOAuthClient Client(bool require, HttpMessageHandler? handler = null) => new(new HttpClient(handler ?? new RejectingHandler()),
        new AppConfig { DatabaseUrl = "x", JwtSecret = "x", Env = "test", GoogleClientId = "id", GoogleRedirectUri = "https://x/cb", GoogleRequirePkce = require });

    [Fact]
    public void ChallengeGiven_AddsS256ParamsToTheUrl()
    {
        var url = Client(false).GetAuthUrl("s", Challenge);
        Assert.Contains($"code_challenge={Challenge}", url);
        Assert.Contains("code_challenge_method=S256", url);
    }

    [Fact]
    public void NoChallenge_UrlHasNoPkce_UntilRequired()
    {
        Assert.DoesNotContain("code_challenge", Client(false).GetAuthUrl("s", null));
        Assert.Throws<AppValidationException>(() => Client(true).GetAuthUrl("s", null));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("has spaces and is not the right length at all, definitely!!")]
    public void MalformedChallenge_Rejected(string bad) =>
        Assert.Throws<AppValidationException>(() => Client(false).GetAuthUrl("s", bad));

    [Theory]
    [InlineData("short")]
    [InlineData("bad chars bad chars bad chars bad chars bad chars!!")]
    public async Task MalformedVerifier_RejectedBeforeAnyNetworkCall(string bad) =>
        await Assert.ThrowsAsync<AppValidationException>(() => Client(false).ExchangeCodeAsync("code", bad, CancellationToken.None));

    [Fact]
    public async Task MissingVerifier_RejectedOnceRequired() =>
        await Assert.ThrowsAsync<AppValidationException>(() => Client(true).ExchangeCodeAsync("code", null, CancellationToken.None));

    [Fact]
    public async Task ValidVerifier_PassesTheShapeCheck()
    {
        var handler = new RejectingHandler();
        await Assert.ThrowsAsync<HttpRequestException>(() => Client(true, handler).ExchangeCodeAsync("code", Verifier, CancellationToken.None));
        Assert.Contains($"code_verifier={Verifier}", handler.LastBody);
    }
}
