using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using WellSpent.Application.Abstractions;
using WellSpent.Domain.Exceptions;
using WellSpent.Infrastructure.Configuration;

namespace WellSpent.Infrastructure.ExternalServices;

/// <summary>Mirrors internal/auth/oauth.go's GoogleOAuth: a hand-rolled authorization-code flow (no golang.org/x/oauth2-equivalent library pulled in — the flow is three HTTP calls and not worth a dependency).</summary>
public sealed class GoogleOAuthClient(HttpClient http, AppConfig config) : IGoogleOAuthClient
{
    private const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string UserInfoEndpoint = "https://www.googleapis.com/oauth2/v3/userinfo";

    private static readonly System.Text.RegularExpressions.Regex ChallengeShape = new("^[A-Za-z0-9_-]{43}$", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex VerifierShape = new("^[A-Za-z0-9._~-]{43,128}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public string GetAuthUrl(string state, string? codeChallenge)
    {
        if (string.IsNullOrEmpty(codeChallenge) ? config.GoogleRequirePkce : !ChallengeShape.IsMatch(codeChallenge))
        {
            throw new AppValidationException("a valid PKCE code challenge is required");
        }
        var query = new Dictionary<string, string>
        {
            ["client_id"] = config.GoogleClientId,
            ["redirect_uri"] = config.GoogleRedirectUri,
            ["response_type"] = "code",
            ["scope"] = "openid email profile",
            ["state"] = state,
            ["access_type"] = "offline",
        };
        if (!string.IsNullOrEmpty(codeChallenge))
        {
            query["code_challenge"] = codeChallenge;
            query["code_challenge_method"] = "S256";
        }
        var queryString = string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return $"{AuthEndpoint}?{queryString}";
    }

    public async Task<GoogleUserInfo> ExchangeCodeAsync(string code, string? codeVerifier, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(codeVerifier) ? config.GoogleRequirePkce : !VerifierShape.IsMatch(codeVerifier))
        {
            throw new AppValidationException("a valid PKCE code verifier is required");
        }
        var form = new Dictionary<string, string>
        {
            ["client_id"] = config.GoogleClientId,
            ["client_secret"] = config.GoogleClientSecret,
            ["code"] = code,
            ["redirect_uri"] = config.GoogleRedirectUri,
            ["grant_type"] = "authorization_code",
        };
        if (!string.IsNullOrEmpty(codeVerifier))
        {
            form["code_verifier"] = codeVerifier;
        }
        var tokenResponse = await http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), ct);
        tokenResponse.EnsureSuccessStatusCode();
        var token = await tokenResponse.Content.ReadFromJsonAsync(ExternalJsonContext.Default.GoogleTokenResponse, ct)
            ?? throw new InvalidOperationException("google oauth: empty token response");

        using var request = new HttpRequestMessage(HttpMethod.Get, UserInfoEndpoint);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.AccessToken);
        var userInfoResponse = await http.SendAsync(request, ct);
        userInfoResponse.EnsureSuccessStatusCode();
        var info = await userInfoResponse.Content.ReadFromJsonAsync(ExternalJsonContext.Default.GoogleUserInfoResponse, ct)
            ?? throw new InvalidOperationException("google oauth: empty userinfo response");

        // Missing or malformed counts as unverified: linking by email must fail closed.
        var verified = info.EmailVerified.ValueKind == JsonValueKind.True
            || (info.EmailVerified.ValueKind == JsonValueKind.String && info.EmailVerified.GetString() == "true");
        return new GoogleUserInfo(info.Sub, info.Email, info.GivenName, info.FamilyName, verified);
    }

    internal sealed record GoogleTokenResponse([property: JsonPropertyName("access_token")] string AccessToken);

    internal sealed record GoogleUserInfoResponse(
        string Sub,
        string Email,
        [property: JsonPropertyName("given_name")] string GivenName,
        [property: JsonPropertyName("family_name")] string FamilyName,
        [property: JsonPropertyName("email_verified")] JsonElement EmailVerified);
}
