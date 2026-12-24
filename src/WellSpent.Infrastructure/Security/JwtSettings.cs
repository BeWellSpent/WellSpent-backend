using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace WellSpent.Infrastructure.Security;

/// <summary>One definition of how access tokens are issued and checked, shared by <see cref="JwtService"/> and the API's bearer validation (#161).</summary>
public static class JwtSettings
{
    public const string Issuer = "wellspent-api";
    public const string Audience = "wellspent-app";
    public const int MinSecretBytes = 32;

    /// <summary>Fails startup on a secret too short for HS256, so a weak one is never silently used.</summary>
    public static string RequireStrongSecret(string secret) =>
        Encoding.UTF8.GetByteCount(secret) >= MinSecretBytes
            ? secret
            : throw new InvalidOperationException($"JWT_SECRET must be at least {MinSecretBytes} bytes");

    public static TokenValidationParameters ValidationParameters(string secret) => new()
    {
        ValidateIssuer = true,
        ValidIssuer = Issuer,
        ValidateAudience = true,
        ValidAudience = Audience,
        ValidateLifetime = true,
        RequireExpirationTime = true,
        ValidateIssuerSigningKey = true,
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        ClockSkew = TimeSpan.FromSeconds(30),
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
    };
}
