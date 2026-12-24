namespace WellSpent.Infrastructure.Configuration;

/// <summary>
/// Mirrors internal/config/config.go field-for-field (scoped to what Auth/User
/// need so far — later domains extend this the same way the Go Config struct
/// grew per-feature). Loads ENV (default "dev"), then .env.&lt;ENV&gt; from the
/// repo root if present (non-fatal — prod injects vars directly via Cloud Run
/// secrets), same as Go's godotenv.Load.
/// </summary>
public sealed class AppConfig
{
    public required string DatabaseUrl { get; init; }
    public required string JwtSecret { get; init; }
    public required string Env { get; init; }

    public string GoogleClientId { get; init; } = "";
    public string GoogleClientSecret { get; init; } = "";
    public string GoogleRedirectUri { get; init; } = "";

    public string AppleClientId { get; init; } = "com.bewellspent.WellSpent";
    public string AppleTeamId { get; init; } = "76FQ7V92H5";
    public string AppleKeyId { get; init; } = "";
    public string ApplePrivateKey { get; init; } = "";
    /// <summary>Refuse Apple sign-in without a nonce. Off until the iOS build that sends one is the minimum build (#161).</summary>
    public bool AppleRequireNonce { get; init; }
    /// <summary>Refuse Google sign-in without PKCE. Off until the iOS build that sends it is the minimum build (#161).</summary>
    public bool GoogleRequirePkce { get; init; }

    /// <summary>JWT provider token auth (not certificate-based) — same APNS_AUTH_KEY .p8 file Go's apns2 client reads.</summary>
    public string ApnsKeyId { get; init; } = "";
    public string ApnsTeamId { get; init; } = "";
    public string ApnsAuthKey { get; init; } = "";
    public string ApnsBundleId { get; init; } = "com.bewellspent.WellSpent";

    /// <summary>"sandbox" (Debug builds, TestFlight) or "production".</summary>
    public string ApnsEnvironment { get; init; } = "sandbox";

    public string EncryptionKey { get; init; } = "";

    public string ResendApiKey { get; init; } = "";
    public string ResendFromEmail { get; init; } = "WellSpent <noreply@wellspent.app>";
    public string FrontendUrl { get; init; } = "http://localhost:3000";

    public string TurnstileSecretKey { get; init; } = "";
    public bool CaptchaEnforcementEnabled { get; init; }
    public bool OwnTransferPairingEnabled { get; init; }
    /// <summary>Operator-set minimum iOS build and where to install it from; both must be set and valid, or nothing is enforced.</summary>
    public string AppMinBuildIos { get; init; } = "";
    public string AppUpdateUrlIos { get; init; } = "";
    public bool EmailVerificationEnabled { get; init; } = true;

    public bool AppAttestEnforcementEnabled { get; init; }
    public string AppAttestAppId { get; init; } = "";
    public bool AppAttestAllowDevelopment { get; init; }

    /// <summary>Per-IP token bucket on every route; same env vars and defaults as the Go backend.</summary>
    public int RateLimitRps { get; init; } = 10;
    public int RateLimitBurst { get; init; } = 30;

    /// <summary>Comma-separated, same env var and default as the Go backend's CORSAllowedOrigins.</summary>
    public string[] CorsAllowedOrigins { get; init; } = [];

    public string PlaidClientId { get; init; } = "";
    public string PlaidSecret { get; init; } = "";
    public string PlaidEnv { get; init; } = "sandbox";
    public int PlaidHttpMaxRetries { get; init; } = 3;
    // Same env var as Go's PLAID_HTTP_RETRY_DELAY, but plain seconds here, not a Go duration string like "5s".
    public TimeSpan PlaidHttpRetryDelay { get; init; } = TimeSpan.FromSeconds(5);
    public bool PlaidLogRedactSensitive { get; init; } = true;

    /// <summary>Public URL Plaid POSTs webhooks to (e.g. "https://api.bewellspent.com/webhooks/plaid"). Empty in dev, which has no public URL — CreateLinkToken simply omits the field, and no webhook ever arrives, same as before this feature.</summary>
    public string PlaidWebhookUrl { get; init; } = "";

    /// <summary>Sent as Postgres' application_name — distinct per deployed process.</summary>
    public string ApplicationName => $"wellspent-api-{Env}";

    public static AppConfig Load()
    {
        var env = Environment.GetEnvironmentVariable("ENV") ?? "dev";

        var envFile = Path.Combine(RepoRoot.Find(), $".env.{env}");
        if (File.Exists(envFile))
        {
            DotNetEnv.Env.Load(envFile);
        }

        return new AppConfig
        {
            DatabaseUrl = RequireEnv("DATABASE_URL"),
            JwtSecret = Security.JwtSettings.RequireStrongSecret(RequireEnv("JWT_SECRET")),
            Env = env,

            GoogleClientId = OptionalEnv("GOOGLE_CLIENT_ID", ""),
            GoogleClientSecret = OptionalEnv("GOOGLE_CLIENT_SECRET", ""),
            GoogleRedirectUri = OptionalEnv("GOOGLE_REDIRECT_URI", ""),

            AppleClientId = OptionalEnv("APPLE_CLIENT_ID", "com.bewellspent.WellSpent"),
            AppleTeamId = OptionalEnv("APPLE_TEAM_ID", "76FQ7V92H5"),
            AppleKeyId = OptionalEnv("APPLE_KEY_ID", ""),
            ApplePrivateKey = NormalizePemKey(OptionalEnv("APPLE_PRIVATE_KEY", "")),
            AppleRequireNonce = OptionalEnv("APPLE_REQUIRE_NONCE", "false") == "true",
            GoogleRequirePkce = OptionalEnv("GOOGLE_REQUIRE_PKCE", "false") == "true",

            ApnsKeyId = OptionalEnv("APNS_KEY_ID", ""),
            ApnsTeamId = OptionalEnv("APNS_TEAM_ID", ""),
            ApnsAuthKey = NormalizePemKey(OptionalEnv("APNS_AUTH_KEY", "")),
            ApnsBundleId = OptionalEnv("APNS_BUNDLE_ID", "com.bewellspent.WellSpent"),
            ApnsEnvironment = OptionalEnv("APNS_ENVIRONMENT", "sandbox"),

            EncryptionKey = OptionalEnv("ENCRYPTION_KEY", ""),

            ResendApiKey = OptionalEnv("RESEND_API_KEY", ""),
            ResendFromEmail = OptionalEnv("RESEND_FROM_EMAIL", "WellSpent <noreply@wellspent.app>"),
            FrontendUrl = OptionalEnv("FRONTEND_URL", "http://localhost:3000"),

            TurnstileSecretKey = OptionalEnv("TURNSTILE_SECRET_KEY", ""),
            CaptchaEnforcementEnabled = OptionalEnv("CAPTCHA_ENFORCEMENT_ENABLED", "false") == "true",
            OwnTransferPairingEnabled = OptionalEnv("OWN_TRANSFER_PAIRING_ENABLED", "false") == "true",
            AppMinBuildIos = OptionalEnv("APP_MIN_BUILD_IOS", ""),
            AppUpdateUrlIos = OptionalEnv("APP_UPDATE_URL_IOS", ""),
            EmailVerificationEnabled = OptionalEnv("EMAIL_VERIFICATION_ENABLED", env == "prod" ? "true" : "false") == "true",
            AppAttestEnforcementEnabled = OptionalEnv("APP_ATTEST_ENFORCEMENT_ENABLED", "false") == "true",
            AppAttestAppId = OptionalEnv("APP_ATTEST_APP_ID", "76FQ7V92H5.com.bewellspent.WellSpent"),
            AppAttestAllowDevelopment = OptionalEnv("APP_ATTEST_ALLOW_DEVELOPMENT", env == "prod" ? "false" : "true") == "true",
            RateLimitRps = int.Parse(OptionalEnv("RATE_LIMIT_RPS", "10")),
            RateLimitBurst = int.Parse(OptionalEnv("RATE_LIMIT_BURST", "30")),

            CorsAllowedOrigins = OptionalEnv("CORS_ALLOWED_ORIGINS", "http://localhost:5173,http://localhost:3000")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),

            PlaidClientId = OptionalEnv("PLAID_CLIENT_ID", ""),
            PlaidSecret = OptionalEnv("PLAID_SECRET", ""),
            PlaidEnv = OptionalEnv("PLAID_ENV", "sandbox"),
            PlaidHttpMaxRetries = int.Parse(OptionalEnv("PLAID_HTTP_MAX_RETRIES", "3")),
            PlaidHttpRetryDelay = TimeSpan.FromSeconds(int.Parse(OptionalEnv("PLAID_HTTP_RETRY_DELAY", "5"))),
            PlaidLogRedactSensitive = OptionalEnv("PLAID_LOG_REDACT_SENSITIVE", "true") == "true",
            PlaidWebhookUrl = OptionalEnv("PLAID_WEBHOOK_URL", ""),
        };
    }

    private static string RequireEnv(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"{name} is required");

    private static string OptionalEnv(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) ?? fallback;

    // Converts a literal `\n` two-character sequence (as found in a raw Cloud
    // Run env var) into a real newline, so a PEM parser can decode it — mirrors
    // config.NormalizePEMKey exactly. A value already containing real
    // newlines (local dev via DotNetEnv) passes through unchanged.
    private static string NormalizePemKey(string key) => key.Replace("\\n", "\n");
}

/// <summary>
/// Locates the WellSpent-backend repo root (identified by WellSpent.slnx) by
/// walking up from the running assembly's directory.
/// </summary>
internal static class RepoRoot
{
    public static string Find()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WellSpent.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName
            ?? throw new InvalidOperationException("Could not locate WellSpent-backend repo root (WellSpent.slnx not found)");
    }
}
