using System.Text.Json;
using System.Text.Json.Serialization;

namespace WellSpent.Infrastructure.ExternalServices;

/// <summary>Source-generated JSON for the responses read from Google, Apple and Cloudflare (no runtime reflection, issue #171).</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(GoogleOAuthClient.GoogleTokenResponse))]
[JsonSerializable(typeof(GoogleOAuthClient.GoogleUserInfoResponse))]
[JsonSerializable(typeof(TurnstileCaptchaVerifier.TurnstileResponse))]
[JsonSerializable(typeof(AppleAuthClient.AppleTokenResponse))]
[JsonSerializable(typeof(AppleAuthClient.JwksResponse))]
internal sealed partial class ExternalJsonContext : JsonSerializerContext;
