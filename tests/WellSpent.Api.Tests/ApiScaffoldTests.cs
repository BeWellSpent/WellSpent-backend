using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.JsonWebTokens;
using WellSpent.Infrastructure.Configuration;
using WellSpent.Infrastructure.Security;
using Xunit;

namespace WellSpent.Api.Tests;

/// <summary>
/// Pipeline-level smoke tests (DI, JWT middleware, error mapping) using a
/// real authenticated endpoint (GET /rest/v1/users/me) rather than a
/// throwaway debug route, now that one exists (B2). DATABASE_URL points
/// nowhere reachable here on purpose — these tests only need to prove
/// authentication happens before the handler runs, not exercise real
/// business behavior (that's WellSpent.Application.Tests's job, with a
/// mocked repository). A valid token that passes the 401 gate still fails
/// downstream with a 500 (DB unreachable) — asserted as "anything but 401",
/// which is the only claim this layer needs to make.
/// </summary>
public sealed class ApiScaffoldTests : IDisposable
{
    private const string TestJwtSecret = "test-secret-at-least-64-bytes-long-so-that-hs512-can-sign-it-too-0123456789";

    private readonly WebApplicationFactory<Program> _factory;

    public ApiScaffoldTests()
    {
        // ENV points at a value with no matching .env.<env> file, so
        // AppConfig.Load() never tries to read real secrets off disk during
        // tests — DATABASE_URL/JWT_SECRET below are the only source.
        Environment.SetEnvironmentVariable("ENV", "test");
        Environment.SetEnvironmentVariable("JWT_SECRET", TestJwtSecret);
        // Only needs to be a syntactically valid DATABASE_URL — nothing here
        // needs it to actually connect. Same postgresql:// URI shape as
        // every real .env file uses (see PostgresConnectionString).
        Environment.SetEnvironmentVariable("DATABASE_URL", "postgresql://user:pass@localhost:5432/db?sslmode=disable");

        _factory = new WebApplicationFactory<Program>();
    }

    [Fact]
    public async Task Health_ReturnsOk()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void EveryApplicationService_ResolvesFromDi()
    {
        using var scope = _factory.Services.CreateScope();
        var services = typeof(WellSpent.Application.DependencyInjection).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.Name.EndsWith("Service") && t.Namespace?.StartsWith("WellSpent.Application") == true)
            .ToList();

        Assert.NotEmpty(services);
        foreach (var type in services)
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService(type));
        }
    }

    [Fact]
    public async Task UsersMe_WithoutToken_ReturnsUnauthorized()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/rest/v1/users/me");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task UsersMe_WithValidToken_PassesAuthentication()
    {
        var client = _factory.CreateClient();
        var token = IssueToken(Guid.NewGuid().ToString(), TestJwtSecret);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/rest/v1/users/me");

        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task UsersMe_WithTokenSignedByDifferentSecret_ReturnsUnauthorized()
    {
        var client = _factory.CreateClient();
        var token = IssueToken(Guid.NewGuid().ToString(), "a-completely-different-secret-value-xx");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/rest/v1/users/me");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("someone-else", JwtSettings.Audience, SecurityAlgorithms.HmacSha256)]
    [InlineData(JwtSettings.Issuer, "another-app", SecurityAlgorithms.HmacSha256)]
    [InlineData(null, null, SecurityAlgorithms.HmacSha256)]
    [InlineData(JwtSettings.Issuer, JwtSettings.Audience, SecurityAlgorithms.HmacSha512)]
    public async Task UsersMe_WithWrongIssuerAudienceOrAlgorithm_ReturnsUnauthorized(string? issuer, string? audience, string algorithm)
    {
        var client = _factory.CreateClient();
        var token = IssueToken(Guid.NewGuid().ToString(), TestJwtSecret, issuer, audience, algorithm);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/rest/v1/users/me");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public void GeneratedToken_CarriesIssuerAudienceAndSub_AndShortSecretsAreRefused()
    {
        var userId = Guid.NewGuid();
        var token = new JwtService(new AppConfig { DatabaseUrl = "x", JwtSecret = TestJwtSecret, Env = "test" }).GenerateToken(userId, TimeSpan.FromMinutes(5));
        var parsed = new JsonWebTokenHandler().ReadJsonWebToken(token);

        Assert.Equal(JwtSettings.Issuer, parsed.Issuer);
        Assert.Contains(JwtSettings.Audience, parsed.Audiences);
        Assert.Equal(userId.ToString(), parsed.Subject);
        Assert.Throws<InvalidOperationException>(() => JwtSettings.RequireStrongSecret(new string('x', 31)));
        Assert.Equal(new string('x', 32), JwtSettings.RequireStrongSecret(new string('x', 32)));
    }

    // Mints a token the same shape as internal/auth/jwt.go's
    // GenerateTokenWithLifetime: HS256, a "sub" claim carrying the user id,
    // standard exp/iat claims. Proves the API's JWT middleware accepts a
    // token shaped like the one the Go backend issues.
    private static string IssueToken(string userId, string secret, string? issuer = JwtSettings.Issuer, string? audience = JwtSettings.Audience, string algorithm = SecurityAlgorithms.HmacSha256)
    {
        var handler = new JsonWebTokenHandler();
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = new Dictionary<string, object> { ["sub"] = userId },
            Expires = DateTime.UtcNow.AddMinutes(5),
            IssuedAt = DateTime.UtcNow,
            SigningCredentials = new SigningCredentials(key, algorithm),
        };
        return handler.CreateToken(descriptor);
    }

    public void Dispose() => _factory.Dispose();
}
