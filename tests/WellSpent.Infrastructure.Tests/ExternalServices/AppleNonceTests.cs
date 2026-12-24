using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using WellSpent.Infrastructure.Configuration;
using WellSpent.Infrastructure.ExternalServices;

namespace WellSpent.Infrastructure.Tests.ExternalServices;

/// <summary>Signs real RS256 identity tokens in-process and serves their key as Apple's JWKS, so the nonce check runs inside the full verification.</summary>
public sealed class AppleNonceTests
{
    private const string Kid = "test-kid";
    private const string RawNonce = "raw-nonce-0123456789abcdef";

    private sealed class JwksHandler(RSAParameters key) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = $$"""{"keys":[{"kty":"RSA","kid":"{{Kid}}","n":"{{Base64UrlEncoder.Encode(key.Modulus!)}}","e":"{{Base64UrlEncoder.Encode(key.Exponent!)}}"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private static string Sha256Hex(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    private static (AppleAuthClient Client, string Token) Build(string? nonceClaim, bool requireNonce)
    {
        using var rsa = RSA.Create(2048);
        var parameters = rsa.ExportParameters(true);
        var claims = new Dictionary<string, object> { ["sub"] = "apple-sub", ["email"] = "a@example.com" };
        if (nonceClaim is not null)
        {
            claims["nonce"] = nonceClaim;
        }
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://appleid.apple.com",
            Audience = "com.test.app",
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = claims,
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(parameters) { KeyId = Kid }, SecurityAlgorithms.RsaSha256),
        });
        var config = new AppConfig { DatabaseUrl = "x", JwtSecret = "x", Env = "test", AppleClientId = "com.test.app", AppleRequireNonce = requireNonce };
        return (new AppleAuthClient(new HttpClient(new JwksHandler(parameters)), config), token);
    }

    [Fact]
    public async Task MatchingNonce_Passes()
    {
        var (client, token) = Build(Sha256Hex(RawNonce), requireNonce: true);
        var identity = await client.VerifyIdentityTokenAsync(token, RawNonce, CancellationToken.None);
        Assert.Equal("apple-sub", identity.Sub);
    }

    [Fact]
    public async Task WrongNonce_Rejected()
    {
        var (client, token) = Build(Sha256Hex("someone-elses-nonce"), requireNonce: false);
        await Assert.ThrowsAsync<SecurityTokenException>(() => client.VerifyIdentityTokenAsync(token, RawNonce, CancellationToken.None));
    }

    [Fact]
    public async Task NonceSentButTokenHasNone_Rejected()
    {
        var (client, token) = Build(null, requireNonce: false);
        await Assert.ThrowsAsync<SecurityTokenException>(() => client.VerifyIdentityTokenAsync(token, RawNonce, CancellationToken.None));
    }

    [Fact]
    public async Task NoNonceSent_AllowedUntilRequired()
    {
        var (client, token) = Build(null, requireNonce: false);
        Assert.Equal("apple-sub", (await client.VerifyIdentityTokenAsync(token, null, CancellationToken.None)).Sub);
    }

    [Fact]
    public async Task NoNonceSent_RejectedOnceRequired()
    {
        var (client, token) = Build(null, requireNonce: true);
        await Assert.ThrowsAsync<SecurityTokenException>(() => client.VerifyIdentityTokenAsync(token, null, CancellationToken.None));
    }
}
