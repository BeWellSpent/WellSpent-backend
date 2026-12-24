namespace WellSpent.Application.Abstractions;

public sealed record GoogleUserInfo(string Sub, string Email, string GivenName, string FamilyName, bool EmailVerified);

/// <summary>Mirrors internal/auth/oauth.go's GoogleOAuth.</summary>
public interface IGoogleOAuthClient
{
    /// <summary>Adds an S256 PKCE challenge when given.</summary>
    string GetAuthUrl(string state, string? codeChallenge);
    Task<GoogleUserInfo> ExchangeCodeAsync(string code, string? codeVerifier, CancellationToken ct);
}
