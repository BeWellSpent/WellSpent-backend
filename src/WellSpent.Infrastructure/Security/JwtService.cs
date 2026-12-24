using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using WellSpent.Application.Abstractions;
using WellSpent.Infrastructure.Configuration;

namespace WellSpent.Infrastructure.Security;

/// <summary>HS256 access token: a "sub" claim plus exp/iat and the fixed issuer and audience from <see cref="JwtSettings"/>.</summary>
public sealed class JwtService(AppConfig config) : IJwtService
{
    public string GenerateToken(Guid userId, TimeSpan lifetime)
    {
        var handler = new JsonWebTokenHandler();
        var now = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = JwtSettings.Issuer,
            Audience = JwtSettings.Audience,
            Claims = new Dictionary<string, object> { ["sub"] = userId.ToString() },
            IssuedAt = now,
            Expires = now.Add(lifetime),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config.JwtSecret)),
                SecurityAlgorithms.HmacSha256),
        };
        return handler.CreateToken(descriptor);
    }
}
